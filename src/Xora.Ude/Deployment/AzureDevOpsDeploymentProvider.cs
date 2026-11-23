using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Xora.Ude.Deployment
{
    /// <summary>
    /// Queues an existing Azure DevOps YAML pipeline (Pipelines REST API 7.1, <c>POST …/_apis/pipelines/{id}/runs</c>)
    /// with the environment's target value in a runtime parameter, then polls the run until it completes. The
    /// pipeline (with Microsoft's "Create Deployable Package" and Power Platform "Deploy Package" tasks and its own
    /// service connection) does the deployment; approvals and checks configured in Azure DevOps still apply. The
    /// result is the run's own result. Nothing here is hard-coded: organization, project, pipeline, branch and
    /// parameter name come from settings, the target value from the environment.
    /// </summary>
    public sealed class AzureDevOpsDeploymentProvider : IUdeDeploymentProvider
    {
        public const string SecretName = "ado-pat";
        public const string StageQueue = "queue";
        public const string StageRun = "run";

        private static readonly Regex OrganizationUrl = new Regex(@"^https://(dev\.azure\.com/[A-Za-z0-9][A-Za-z0-9\-_.]{0,99}|[A-Za-z0-9][A-Za-z0-9\-]{0,99}\.visualstudio\.com)/?$", RegexOptions.CultureInvariant);
        private static readonly Regex ProjectName = new Regex(@"^[^/\\:*?""<>|#%&]{1,64}$", RegexOptions.CultureInvariant);
        private static readonly Regex ParameterName = new Regex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
        private static readonly Regex BranchName = new Regex(@"^[A-Za-z0-9._/\-]{1,200}$", RegexOptions.CultureInvariant);

        private readonly SecretStore secrets;
        private readonly HttpMessageHandler handler;
        private readonly TimeSpan pollInterval;

        public AzureDevOpsDeploymentProvider(SecretStore secrets, HttpMessageHandler handler = null, TimeSpan? pollInterval = null)
        {
            this.secrets = secrets;
            this.handler = handler;
            this.pollInterval = pollInterval ?? TimeSpan.FromSeconds(15);
        }

        public string Method => DeploymentMethods.AzureDevOps;

        public string DisplayName => "Azure DevOps pipeline";

        /// <summary>Checks the settings; returns null when complete, else what is missing. Public for tests and the UI.</summary>
        public static string CheckSettings(UdeSettings settings, bool hasToken)
        {
            if (settings == null || string.IsNullOrWhiteSpace(settings.AdoOrganizationUrl) || !OrganizationUrl.IsMatch(settings.AdoOrganizationUrl.Trim()))
            {
                return "Set the Azure DevOps organization URL (https://dev.azure.com/yourorg) in UDE Manager settings.";
            }

            if (string.IsNullOrWhiteSpace(settings.AdoProject) || !ProjectName.IsMatch(settings.AdoProject.Trim()))
            {
                return "Set the Azure DevOps project in UDE Manager settings.";
            }

            if (settings.AdoPipelineId == null || settings.AdoPipelineId <= 0)
            {
                return "Set the pipeline ID (the number in the pipeline's URL, definitionId=…) in UDE Manager settings.";
            }

            if (string.IsNullOrWhiteSpace(settings.AdoTargetParameter) || !ParameterName.IsMatch(settings.AdoTargetParameter))
            {
                return "Set the name of the pipeline parameter that selects the target environment.";
            }

            if (!string.IsNullOrWhiteSpace(settings.AdoBranch) && !BranchName.IsMatch(settings.AdoBranch.Trim()))
            {
                return "The branch name contains characters that are not allowed.";
            }

            if (!hasToken)
            {
                return "Add an Azure DevOps personal access token (scope: Build, Read & execute) in UDE Manager settings.";
            }

            return null;
        }

        public ProviderCapabilities GetCapabilities(UdeEnvironment environment, UdeSettings settings)
        {
            var problem = CheckSettings(settings, secrets.Has(SecretName));
            if (problem == null && !UdeValidation.IsPipelineValue(environment?.PipelineTarget))
            {
                problem = "Set this environment's pipeline target value (what the pipeline's '" + settings.AdoTargetParameter + "' parameter receives).";
            }

            return new ProviderCapabilities
            {
                Available = problem == null,
                Reason = problem,
                Full = true,
                Incremental = false,
                SyncOnly = false,
                ChoosesDbSync = false,
                UsesLocalPackage = false,
            };
        }

        public IReadOnlyList<DeploymentStage> PlanStages(DeploymentRequest request) => new List<DeploymentStage>
        {
            new DeploymentStage { Key = StageQueue, Title = "Queue pipeline run", State = StageState.Pending },
            new DeploymentStage { Key = StageRun, Title = "Pipeline run (build and deploy as defined in Azure DevOps)", State = StageState.Pending },
        };

        /// <summary>The JSON body of the run request. Public for tests.</summary>
        public static string BuildRunBody(UdeSettings settings, UdeEnvironment environment)
        {
            var body = new Dictionary<string, object>
            {
                ["templateParameters"] = new Dictionary<string, object> { [settings.AdoTargetParameter] = environment.PipelineTarget },
            };
            if (!string.IsNullOrWhiteSpace(settings.AdoBranch))
            {
                var branch = settings.AdoBranch.Trim();
                body["resources"] = new Dictionary<string, object>
                {
                    ["repositories"] = new Dictionary<string, object>
                    {
                        ["self"] = new Dictionary<string, object> { ["refName"] = branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch },
                    },
                };
            }

            return new JavaScriptSerializer().Serialize(body);
        }

        public static string RunsUrl(UdeSettings settings) =>
            settings.AdoOrganizationUrl.Trim().TrimEnd('/') + "/" + Uri.EscapeDataString(settings.AdoProject.Trim()) + "/_apis/pipelines/" + settings.AdoPipelineId + "/runs";

        public async Task DeployAsync(TargetContext context, CancellationToken cancellationToken)
        {
            var settings = context.Settings;
            var target = context.Target;
            var capabilities = GetCapabilities(context.Environment, settings);
            if (!capabilities.Available)
            {
                Fail(context, StageQueue, capabilities.Reason);
                return;
            }

            var token = secrets.Get(SecretName);
            using (var client = handler == null ? new HttpClient() : new HttpClient(handler, false))
            {
                client.Timeout = TimeSpan.FromSeconds(60);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + token)));
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                context.Begin(StageQueue, "Pipeline " + settings.AdoPipelineId + " · " + settings.AdoTargetParameter + "=" + context.Environment.PipelineTarget);
                var url = RunsUrl(settings) + "?api-version=7.1";
                Dictionary<string, object> run;
                using (var content = new StringContent(BuildRunBody(settings, context.Environment), Encoding.UTF8, "application/json"))
                using (var response = await client.PostAsync(url, content, cancellationToken).ConfigureAwait(false))
                {
                    var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    context.WriteLog("POST " + url + " -> " + (int)response.StatusCode);
                    if (!response.IsSuccessStatusCode)
                    {
                        Fail(context, StageQueue, DescribeHttpError(response.StatusCode, text));
                        return;
                    }

                    run = Parse(text);
                }

                var runId = Read(run, "id");
                target.OperationId = runId;
                target.RunUrl = ReadLink(run);
                context.Complete(StageQueue, StageState.Done, "Run " + runId);
                context.Begin(StageRun, Read(run, "state") ?? "inProgress");

                var statusUrl = RunsUrl(settings) + "/" + Uri.EscapeDataString(runId ?? string.Empty) + "?api-version=7.1";
                var failures = 0;
                while (true)
                {
                    try
                    {
                        await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        target.State = DeploymentState.Unknown;
                        target.Error = "Xora stopped watching the run. The pipeline keeps running in Azure DevOps.";
                        target.SuggestedAction = "Open the run in Azure DevOps to follow or cancel it.";
                        context.Complete(StageRun, StageState.Skipped);
                        throw;
                    }

                    try
                    {
                        using (var response = await client.GetAsync(statusUrl, cancellationToken).ConfigureAwait(false))
                        {
                            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (!response.IsSuccessStatusCode)
                            {
                                throw new HttpRequestException(DescribeHttpError(response.StatusCode, text));
                            }

                            run = Parse(text);
                            failures = 0;
                        }
                    }
                    catch (HttpRequestException ex) when (++failures < 8)
                    {
                        context.WriteLog("Status check failed (" + failures + "): " + ex.Message);
                        continue;
                    }
                    catch (HttpRequestException ex)
                    {
                        target.State = DeploymentState.Unknown;
                        target.Error = "Lost contact with Azure DevOps: " + ex.Message;
                        target.SuggestedAction = "Open the run in Azure DevOps for its result.";
                        context.Complete(StageRun, StageState.Skipped);
                        return;
                    }

                    var state = Read(run, "state");
                    if (!string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        var stage = context.Stage(StageRun);
                        if (stage != null && stage.Detail != state)
                        {
                            stage.Detail = state;
                            context.Changed?.Invoke();
                        }

                        continue;
                    }

                    var result = Read(run, "result");
                    context.WriteLog("Run " + runId + " completed: " + result);
                    switch ((result ?? string.Empty).ToLowerInvariant())
                    {
                        case "succeeded":
                            target.State = DeploymentState.Succeeded;
                            target.Verified = true;
                            context.Complete(StageRun, StageState.Done, "Azure DevOps reported the run succeeded.");
                            break;
                        case "canceled":
                            target.State = DeploymentState.Canceled;
                            target.Error = "The pipeline run was canceled in Azure DevOps.";
                            context.Complete(StageRun, StageState.Failed, target.Error);
                            break;
                        default:
                            target.State = DeploymentState.Failed;
                            target.Error = "The pipeline run ended with result '" + (result ?? "unknown") + "'.";
                            target.SuggestedAction = "Open the run in Azure DevOps to see the failing task and its log.";
                            context.Complete(StageRun, StageState.Failed, target.Error);
                            break;
                    }

                    return;
                }
            }
        }

        /// <summary>A readable error for an Azure DevOps HTTP failure (the response's message, never the token). Public for tests.</summary>
        public static string DescribeHttpError(HttpStatusCode status, string body)
        {
            string message = null;
            try
            {
                message = Parse(body)?.TryGetValue("message", out var m) == true ? m as string : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
            }

            switch (status)
            {
                case HttpStatusCode.Unauthorized:
                case HttpStatusCode.NonAuthoritativeInformation: // expired PATs are redirected to a sign-in page
                    return "Azure DevOps rejected the personal access token (expired or wrong organization).";
                case HttpStatusCode.Forbidden:
                    return "The token is not allowed to queue this pipeline (needs Build: Read & execute). " + message;
                case HttpStatusCode.NotFound:
                    return "The project or pipeline was not found. Check the settings. " + message;
                default:
                    return "Azure DevOps returned " + (int)status + ": " + (message ?? "no details");
            }
        }

        private static Dictionary<string, object> Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json) || json.TrimStart()[0] != '{')
            {
                return new Dictionary<string, object>();
            }

            return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.DeserializeObject(json) as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        private static string Read(Dictionary<string, object> data, string key) =>
            data != null && data.TryGetValue(key, out var value) && value != null ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) : null;

        private static string ReadLink(Dictionary<string, object> run)
        {
            if (run.TryGetValue("_links", out var links) && links is Dictionary<string, object> l &&
                l.TryGetValue("web", out var web) && web is Dictionary<string, object> w && w.TryGetValue("href", out var href) && href is string h &&
                h.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return h;
            }

            return null;
        }

        private static void Fail(TargetContext context, string stage, string error)
        {
            context.Target.State = DeploymentState.Failed;
            context.Target.Error = error;
            context.WriteLog("FAILED: " + error);
            context.Complete(stage, StageState.Failed, error);
        }
    }
}
