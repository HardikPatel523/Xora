using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace Xora.Ude.Bridge
{
    /// <summary>Environment fields sent by the page's add/edit form.</summary>
    public sealed class EnvironmentForm
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public string Url { get; set; }

        public string Group { get; set; }

        public string TenantLabel { get; set; }

        public string AccountHint { get; set; }

        public string Method { get; set; }

        public string PipelineTarget { get; set; }
    }

    public sealed class SettingsForm
    {
        public string PacPath { get; set; }

        public string AdoOrganizationUrl { get; set; }

        public string AdoProject { get; set; }

        public int? AdoPipelineId { get; set; }

        public string AdoTargetParameter { get; set; }

        public string AdoBranch { get; set; }

        /// <summary>New token (write-only; never sent back to the page). Null = keep.</summary>
        public string AdoToken { get; set; }

        public bool ClearAdoToken { get; set; }

        public bool ConfirmEveryDeployment { get; set; }
    }

    /// <summary>A validated message from the UDE Manager page.</summary>
    public sealed class UdeMessage
    {
        public string Type { get; set; }

        /// <summary>Environment or deployment id (32 hex).</summary>
        public string Id { get; set; }

        public string EnvironmentId { get; set; }

        public bool DeviceCode { get; set; }

        /// <summary>installPac: the user accepted the PAC CLI package license.</summary>
        public bool AcceptLicense { get; set; }

        /// <summary>modelImport: replace the installed model of the same name (backup, delete, import).</summary>
        public bool Replace { get; set; }

        public string Target { get; set; }

        public string Text { get; set; }

        public string Url { get; set; }

        public string Model { get; set; }

        public int RequestId { get; set; }

        public EnvironmentForm Environment { get; set; }

        public SettingsForm Settings { get; set; }

        public DeploymentRequest Draft { get; set; }

        /// <summary>For <c>deploy</c>: the tenant ids the developer confirmed in the confirmation sheet.</summary>
        public List<string> ConfirmedTenants { get; set; } = new List<string>();
    }

    /// <summary>
    /// Message contract between the UDE Manager page and Visual Studio. Everything from the page is untrusted:
    /// unknown types, malformed ids, oversized values and unexpected enum values are rejected.
    /// <list type="bullet">
    /// <item>page → VS: ready, refresh, rescan, validate{id}, validateAll, signIn{id,deviceCode}, cancelSignIn,
    /// saveEnvironment{environment}, removeEnvironment{id}, open{id,target}, openUrl{url}, readiness{draft,requestId},
    /// deploy{draft,confirmedTenants}, cancelDeploy, retry{id}, pickPackage{requestId}, openLog{id,environmentId?},
    /// selectModel{model}, saveSettings{settings}, copy{text}, log{text}</item>
    /// <item>VS → page: state, workspace, readiness, deployment, history, signIn, packagePicked, toast, busy</item>
    /// </list>
    /// </summary>
    public static class UdeBridge
    {
        public const int MaxMessageLength = 32 * 1024;

        private static readonly HashSet<string> Types = new HashSet<string>(StringComparer.Ordinal)
        {
            "ready", "refresh", "rescan", "validate", "validateAll", "signIn", "cancelSignIn", "saveEnvironment", "removeEnvironment",
            "open", "openUrl", "readiness", "deploy", "cancelDeploy", "retry", "pickPackage", "openLog", "selectModel", "saveSettings",
            "copy", "log", "installPac", "modelExport", "modelImportPick", "modelImport", "modelDelete", "modelReveal",
        };

        private static readonly HashSet<string> Groups = new HashSet<string>(StringComparer.Ordinal) { string.Empty, "Personal", "Internal", "Customer", "Testing" };
        private static readonly HashSet<string> OpenTargets = new HashSet<string>(StringComparer.Ordinal) { "erp", "dataverse", "admin" };

        public static bool TryParse(string json, out UdeMessage message, out string error)
        {
            message = null;
            error = null;
            if (string.IsNullOrEmpty(json) || json.Length > MaxMessageLength)
            {
                error = "empty or oversized message";
                return false;
            }

            Dictionary<string, object> data;
            try
            {
                data = new JavaScriptSerializer { MaxJsonLength = MaxMessageLength, RecursionLimit = 6 }.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                error = "invalid JSON";
                return false;
            }

            if (data == null || !(Get(data, "type") is string type) || !Types.Contains(type))
            {
                error = "unknown message type";
                return false;
            }

            message = new UdeMessage { Type = type, RequestId = Int(data, "requestId", 0, int.MaxValue) ?? 0 };
            switch (type)
            {
                case "validate":
                case "removeEnvironment":
                case "retry":
                    if (!ReadId(data, "id", message, ref error))
                    {
                        return false;
                    }

                    break;

                case "signIn":
                    if (!ReadId(data, "id", message, ref error))
                    {
                        return false;
                    }

                    message.DeviceCode = Bool(data, "deviceCode");
                    break;

                case "open":
                    if (!ReadId(data, "id", message, ref error))
                    {
                        return false;
                    }

                    message.Target = Str(data, "target", 16);
                    if (!OpenTargets.Contains(message.Target ?? string.Empty))
                    {
                        error = "invalid target";
                        return false;
                    }

                    break;

                case "openUrl":
                    message.Url = Str(data, "url", 2048);
                    if (!IsAllowedExternalUrl(message.Url))
                    {
                        error = "url not allowed";
                        return false;
                    }

                    break;

                case "openLog":
                    if (!ReadId(data, "id", message, ref error))
                    {
                        return false;
                    }

                    var env = Str(data, "environmentId", 64);
                    if (env != null && !UdeValidation.IsId(env))
                    {
                        error = "invalid environment id";
                        return false;
                    }

                    message.EnvironmentId = env;
                    break;

                case "modelExport":
                case "modelDelete":
                    message.Model = Str(data, "model", 128);
                    if (!UdeValidation.IsModelName(message.Model))
                    {
                        error = "invalid model";
                        return false;
                    }

                    // Delete: the page sends the model name the developer typed; VS compares it again.
                    message.Text = Str(data, "confirm", 128);
                    break;

                case "modelImport":
                    message.Replace = Get(data, "replace") is bool replace && replace;
                    message.Text = Str(data, "confirm", 128);
                    break;

                case "selectModel":
                    message.Model = Str(data, "model", 128);
                    if (message.Model != null && !UdeValidation.IsModelName(message.Model))
                    {
                        error = "invalid model";
                        return false;
                    }

                    break;

                case "saveEnvironment":
                    message.Environment = ReadEnvironment(Get(data, "environment") as Dictionary<string, object>, ref error);
                    message.DeviceCode = Bool(data, "deviceCode");
                    if (message.Environment == null)
                    {
                        return false;
                    }

                    break;

                case "saveSettings":
                    message.Settings = ReadSettings(Get(data, "settings") as Dictionary<string, object>, ref error);
                    if (message.Settings == null)
                    {
                        return false;
                    }

                    break;

                case "readiness":
                case "deploy":
                    message.Draft = ReadDraft(Get(data, "draft") as Dictionary<string, object>, ref error);
                    if (message.Draft == null)
                    {
                        return false;
                    }

                    if (type == "deploy" && Get(data, "confirmedTenants") is object[] tenants)
                    {
                        message.ConfirmedTenants = tenants.OfType<string>().Where(UdeValidation.IsGuid).Select(t => t.ToLowerInvariant()).Take(50).ToList();
                    }

                    break;

                case "installPac":
                    message.AcceptLicense = Get(data, "acceptLicense") is bool accepted && accepted;
                    if (!message.AcceptLicense)
                    {
                        error = "license not accepted";
                        message = null;
                        return false;
                    }

                    break;

                case "copy":
                case "log":
                    message.Text = Str(data, "text", 16 * 1024);
                    break;
            }

            return true;
        }

        /// <summary>External pages the developer may open: the environments' own hosts and Azure DevOps runs.</summary>
        public static bool IsAllowedExternalUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            {
                return false;
            }

            var host = uri.Host.ToLowerInvariant();
            return host == "dev.azure.com" || host.EndsWith(".visualstudio.com", StringComparison.Ordinal) ||
                   host.EndsWith(".dynamics.com", StringComparison.Ordinal) || host.EndsWith(".dynamics.cn", StringComparison.Ordinal) ||
                   host.EndsWith(".microsoftdynamics.us", StringComparison.Ordinal) || host.EndsWith(".appsplatform.us", StringComparison.Ordinal) ||
                   host == "admin.powerplatform.microsoft.com" || host == "make.powerapps.com" || host == "microsoft.com" || host == "www.microsoft.com" ||
                   host == "aka.ms" || host == "learn.microsoft.com" || host == "www.nuget.org";
        }

        private static EnvironmentForm ReadEnvironment(Dictionary<string, object> data, ref string error)
        {
            if (data == null)
            {
                error = "missing environment";
                return null;
            }

            var form = new EnvironmentForm
            {
                Id = Str(data, "id", 64),
                Name = (Str(data, "name", 80) ?? string.Empty).Trim(),
                Url = Str(data, "url", 300),
                Group = Str(data, "group", 20) ?? string.Empty,
                TenantLabel = (Str(data, "tenantLabel", 80) ?? string.Empty).Trim(),
                AccountHint = (Str(data, "accountHint", 120) ?? string.Empty).Trim(),
                Method = Str(data, "method", 8) ?? DeploymentMethods.PacCli,
                PipelineTarget = (Str(data, "pipelineTarget", 200) ?? string.Empty).Trim(),
            };

            if (form.Id != null && !UdeValidation.IsId(form.Id))
            {
                error = "invalid id";
                return null;
            }

            if (!Groups.Contains(form.Group))
            {
                error = "invalid group";
                return null;
            }

            if (form.Method != DeploymentMethods.PacCli && form.Method != DeploymentMethods.AzureDevOps)
            {
                error = "invalid method";
                return null;
            }

            if (form.PipelineTarget.Length > 0 && !UdeValidation.IsPipelineValue(form.PipelineTarget))
            {
                error = "invalid pipeline target";
                return null;
            }

            if (form.Name.Any(char.IsControl) || form.TenantLabel.Any(char.IsControl) || form.AccountHint.Any(char.IsControl))
            {
                error = "control characters";
                return null;
            }

            return form;
        }

        private static SettingsForm ReadSettings(Dictionary<string, object> data, ref string error)
        {
            if (data == null)
            {
                error = "missing settings";
                return null;
            }

            var form = new SettingsForm
            {
                PacPath = (Str(data, "pacPath", 1024) ?? string.Empty).Trim(),
                AdoOrganizationUrl = (Str(data, "adoOrganizationUrl", 300) ?? string.Empty).Trim(),
                AdoProject = (Str(data, "adoProject", 64) ?? string.Empty).Trim(),
                AdoPipelineId = Int(data, "adoPipelineId", 1, int.MaxValue),
                AdoTargetParameter = (Str(data, "adoTargetParameter", 64) ?? string.Empty).Trim(),
                AdoBranch = (Str(data, "adoBranch", 200) ?? string.Empty).Trim(),
                AdoToken = Str(data, "adoToken", 512),
                ClearAdoToken = Bool(data, "clearAdoToken"),
                ConfirmEveryDeployment = !data.ContainsKey("confirmEveryDeployment") || Bool(data, "confirmEveryDeployment"),
            };

            if (form.PacPath.Length > 0 && !UdeValidation.IsSafeLocalPath(form.PacPath))
            {
                error = "invalid pac path";
                return null;
            }

            if (form.AdoToken != null && (form.AdoToken.Any(char.IsWhiteSpace) || form.AdoToken.Any(char.IsControl)))
            {
                error = "invalid token";
                return null;
            }

            return form;
        }

        private static DeploymentRequest ReadDraft(Dictionary<string, object> data, ref string error)
        {
            if (data == null)
            {
                error = "missing draft";
                return null;
            }

            var draft = new DeploymentRequest
            {
                Model = Str(data, "model", 128),
                PackagePath = Str(data, "packagePath", 1024),
                IncrementalCompile = Bool(data, "incrementalCompile"),
                StopOnFirstFailure = !data.ContainsKey("stopOnFailure") || Bool(data, "stopOnFailure"),
            };

            if (draft.Model != null && !UdeValidation.IsModelName(draft.Model))
            {
                error = "invalid model";
                return null;
            }

            if (!string.IsNullOrEmpty(draft.PackagePath) && !UdeValidation.IsSafeLocalPath(draft.PackagePath))
            {
                error = "invalid package path";
                return null;
            }

            if (!Enum.TryParse(Str(data, "mode", 16) ?? "Incremental", false, out DeploymentMode mode) || !Enum.IsDefined(typeof(DeploymentMode), mode) ||
                !Enum.TryParse(Str(data, "dbSync", 16) ?? "None", false, out DbSyncMode sync) || !Enum.IsDefined(typeof(DbSyncMode), sync))
            {
                error = "invalid mode";
                return null;
            }

            draft.Mode = mode;
            draft.DbSync = sync;
            draft.BuildFirst = !(Get(data, "buildFirst") is bool buildFirst) || buildFirst;
            var source = Str(data, "source", 16) ?? "package";
            if (source != "package" && source != "compile" && source != "installed")
            {
                error = "invalid source";
                return null;
            }

            draft.Source = source == "compile" ? PackageSource.CompileSolution : source == "installed" ? PackageSource.InstalledModel : PackageSource.ExistingPackage;
            if (Get(data, "targets") is object[] targets)
            {
                if (targets.Length > 20)
                {
                    error = "too many targets";
                    return null;
                }

                foreach (var t in targets)
                {
                    if (!(t is string id) || !UdeValidation.IsId(id))
                    {
                        error = "invalid target id";
                        return null;
                    }

                    draft.TargetIds.Add(id);
                }
            }

            return draft;
        }

        private static bool ReadId(Dictionary<string, object> data, string key, UdeMessage message, ref string error)
        {
            var id = Str(data, key, 64);
            if (!UdeValidation.IsId(id))
            {
                error = "invalid id";
                return false;
            }

            message.Id = id;
            return true;
        }

        private static object Get(Dictionary<string, object> data, string key) => data.TryGetValue(key, out var value) ? value : null;

        private static string Str(Dictionary<string, object> data, string key, int max) =>
            Get(data, key) is string s && s.Length <= max && s.IndexOf('\0') < 0 ? s : null;

        private static bool Bool(Dictionary<string, object> data, string key) => Get(data, key) is bool b && b;

        private static int? Int(Dictionary<string, object> data, string key, int min, int max)
        {
            var value = Get(data, key);
            if (value is int i && i >= min && i <= max)
            {
                return i;
            }

            if (value is decimal d && d == Math.Floor(d) && d >= min && d <= max)
            {
                return (int)d;
            }

            return null;
        }
    }
}
