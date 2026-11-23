using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xora.Ude;
using Xora.Ude.Auth;
using Xora.Ude.Pac;

namespace Xora.Tests
{
    /// <summary>A scripted PAC CLI: auth profiles with an active one, env who per URL, deploy outcomes per URL.</summary>
    internal sealed class FakePac : IProcessRunner
    {
        public readonly List<(string name, string user, string url)> Profiles = new List<(string, string, string)>();
        public readonly ConcurrentQueue<string> Calls = new ConcurrentQueue<string>();
        public readonly Dictionary<string, string> AccountByUrl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, (int exit, string[] lines)> DeployByUrl = new Dictionary<string, (int, string[])>(StringComparer.OrdinalIgnoreCase);
        public string Active;
        public TimeSpan DeployDelay = TimeSpan.Zero;
        public readonly Dictionary<string, (int exit, string[] lines)> SyncByUrl = new Dictionary<string, (int, string[])>(StringComparer.OrdinalIgnoreCase);

        /// <summary>db-sync without a scripted outcome reports success (unified-package tests).</summary>
        public bool UnifiedMode;

        /// <summary>The active profile at the moment each deploy ran (proves select-before-run).</summary>
        public readonly List<string> ActiveAtDeploy = new List<string>();

        public Task<ProcessResult> RunAsync(ProcessRequest request, Action<string> onLine, CancellationToken cancellationToken)
        {
            var args = request.Arguments.ToList();
            var line = string.Join(" ", args);
            Calls.Enqueue(line);
            var result = new ProcessResult();
            void Emit(string text)
            {
                result.Lines.Add(text);
                onLine?.Invoke(text);
            }

            string Arg(string name)
            {
                var i = args.IndexOf(name);
                return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
            }

            if (line == "auth list")
            {
                Emit("Index Active Kind      Name              User                 Cloud  Type Environment       Environment Url                         ERP URL");
                for (var i = 0; i < Profiles.Count; i++)
                {
                    var p = Profiles[i];
                    Emit($"[{i + 1}]   {(p.name == Active ? "*" : " ")}      UNIVERSAL {p.name,-17} {p.user,-20} Public User Some Env Name     {p.url,-39} ");
                }
            }
            else if (line.StartsWith("auth select --name ", StringComparison.Ordinal))
            {
                var name = Arg("--name");
                if (Profiles.Any(p => p.name == name))
                {
                    Active = name;
                    Emit("New default profile:");
                }
                else
                {
                    result.ExitCode = 1;
                    Emit("Error: profile not found");
                }
            }
            else if (line.StartsWith("env who", StringComparison.Ordinal))
            {
                var url = Arg("--environment");
                if (AccountByUrl.TryGetValue(url, out var account))
                {
                    Emit("Connected as " + account);
                    Emit("Org ID: 11111111-2222-3333-4444-555555555555");
                    Emit("Unique Name: unq1");
                    Emit("Friendly Name: Dev");
                    Emit("Org URL: " + url);
                    Emit("User Email: " + account);
                    Emit("User ID: 99999999-2222-3333-4444-555555555555");
                    Emit("Environment ID: aaaaaaaa-2222-3333-4444-555555555555");
                    Emit("ERP URL: https://dev.operations.dynamics.com/");
                    Emit("ERP Version: 10.0.2345.10");
                }
                else
                {
                    result.ExitCode = 1;
                    Emit("Error: AADSTS700082: The refresh token has expired. Please run 'pac auth create'.");
                }
            }
            else if (line.StartsWith("package deploy", StringComparison.Ordinal) || line.StartsWith("package db-sync", StringComparison.Ordinal))
            {
                lock (ActiveAtDeploy)
                {
                    ActiveAtDeploy.Add(Active);
                }

                if (DeployDelay > TimeSpan.Zero)
                {
                    Task.Delay(DeployDelay, cancellationToken).Wait(cancellationToken);
                }

                var isSync = line.StartsWith("package db-sync", StringComparison.Ordinal);
                var isUnified = !isSync && args.IndexOf("--package-type") < 0;
                var (exit, lines) = isSync && SyncByUrl.TryGetValue(Arg("--environment") ?? string.Empty, out var syncOutcome) ? syncOutcome
                    : isSync && UnifiedMode ? (0, new[] { "Database synchronization started. AsyncOperationId: 0c0c0c0c-1111-2222-3333-444444444444", "Database synchronization completed successfully." })
                    : isUnified && !DeployByUrl.ContainsKey(Arg("--environment") ?? string.Empty) ? (0, new[] { "Importing package...", "Package deployed successfully" })
                    : DeployByUrl.TryGetValue(Arg("--environment") ?? string.Empty, out var outcome)
                    ? outcome
                    : (0, new[] { "Uploading package 'p.zip' (10 bytes) to Dataverse...", "Deploy started. AsyncOperationId: 0b0b0b0b-1111-2222-3333-444444444444", "Waiting for deploy to complete...", "Deploy completed successfully." });
                foreach (var l in lines)
                {
                    Emit(l);
                }

                result.ExitCode = exit;
            }

            return Task.FromResult(result);
        }
    }

    internal sealed class FakeTenants : ITenantDiscovery
    {
        public readonly Dictionary<string, string> TenantByUrl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Task<string> DiscoverTenantAsync(string environmentUrl, CancellationToken cancellationToken) =>
            Task.FromResult(TenantByUrl.TryGetValue(environmentUrl, out var t) ? t : null);
    }

    internal sealed class FakeHttp : HttpMessageHandler
    {
        public readonly List<(HttpMethod method, string url, string body, string auth)> Requests = new List<(HttpMethod, string, string, string)>();
        public readonly Queue<(HttpStatusCode status, string body)> Responses = new Queue<(HttpStatusCode, string)>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            Requests.Add((request.Method, request.RequestUri.ToString(), body, request.Headers.Authorization?.ToString()));
            var (status, text) = Responses.Count > 0 ? Responses.Dequeue() : (HttpStatusCode.InternalServerError, "{}");
            return new HttpResponseMessage(status) { Content = new StringContent(text) };
        }
    }

    /// <summary>A temporary UDE folder with a dummy pac.exe and a deployable ZIP.</summary>
    internal sealed class UdeFixture : IDisposable
    {
        public UdeFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "xora-ude-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Root);
            PacPath = Path.Combine(Root, "pac.exe");
            File.WriteAllText(PacPath, "not a real pac");
            Package = Path.Combine(Root, "Contoso.zip");
            using (var zip = ZipFile.Open(Package, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("Contoso/bin/Dynamics.AX.Contoso.dll");
                using (var writer = new StreamWriter(entry.Open()))
                {
                    writer.Write("binary");
                }
            }

            Store = new UdeStore(Path.Combine(Root, "ude"));
        }

        public string Root { get; }

        public string PacPath { get; }

        public string Package { get; }

        public UdeStore Store { get; }

        public UdeEnvironment AddEnvironment(FakePac pac, FakeTenants tenants, string name, string url, string tenant, string account)
        {
            var env = new UdeEnvironment
            {
                Id = UdeValidation.NewId(),
                DisplayName = name,
                Url = url,
                TenantId = tenant,
                Account = account,
                Status = ConnectionStatus.Connected,
                LastValidatedUtc = DateTime.UtcNow,
            };
            env.ProfileName = UdeValidation.ProfileNameFor(env.Id);
            Store.Upsert(env);
            pac.Profiles.Add((env.ProfileName, account, url));
            pac.AccountByUrl[url] = account;
            tenants.TenantByUrl[url] = tenant;
            return env;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
