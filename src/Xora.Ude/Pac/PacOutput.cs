using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Xora.Ude.Pac
{
    /// <summary>A row of <c>pac auth list</c>.</summary>
    public sealed class PacProfile
    {
        public int Index { get; set; }

        public bool Active { get; set; }

        public string Name { get; set; }

        public string User { get; set; }

        public string EnvironmentUrl { get; set; }
    }

    /// <summary>What <c>pac env who</c> reports for the selected profile and environment.</summary>
    public sealed class PacWho
    {
        public string OrgId { get; set; }

        public string UniqueName { get; set; }

        public string FriendlyName { get; set; }

        public string OrgUrl { get; set; }

        public string UserEmail { get; set; }

        public string UserId { get; set; }

        public string EnvironmentId { get; set; }

        public string ErpUrl { get; set; }

        public string ErpVersion { get; set; }

        /// <summary>From the "Connected as …" line when present.</summary>
        public string ConnectedAs { get; set; }

        public string Account => !string.IsNullOrEmpty(UserEmail) ? UserEmail : ConnectedAs;
    }

    /// <summary>A deployment event recognized in PAC CLI output.</summary>
    public enum PacEventKind
    {
        None,
        UploadStarted,
        DeployStarted,
        DeployWaiting,
        DeploySucceeded,
        DeployFailed,
        SyncStarted,
        SyncWaiting,
        SyncSucceeded,
        SyncFailed,
        CompileStarted,
        CompileLabels,
        CompileBestPractices,
        CompileSucceeded,
        CompileFailed,
        Packaged,
        Error,
        DeviceCode,
        ReleaseForcesFullSync,

        /// <summary>Package Deployer (unified package) finished: "Package deployed successfully" (PackageDeployedSuccessfully).</summary>
        PackageDeployed,
    }

    public sealed class PacEvent
    {
        public PacEventKind Kind { get; set; }

        public string Value { get; set; }

        public string Extra { get; set; }
    }

    /// <summary>
    /// Parses PAC CLI console output. The patterns are the English message texts of PAC CLI 2.15
    /// (<c>loc/en-US/strings.json</c>: <c>PackageDeployErp*</c>, <c>PackageDbSync*</c>, <c>PackageCompile*</c>,
    /// <c>Org*</c>, <c>AuthListHeader</c>). Anything unrecognized is kept in the log, never interpreted as success.
    /// </summary>
    public static class PacOutput
    {
        private static readonly Regex Guid = new Regex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);
        private static readonly Regex DeviceUrl = new Regex(@"https://[^\s]*devicelogin[^\s]*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex DeviceCodeValue = new Regex(@"enter the code\s+([A-Z0-9]{6,12})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex Packaged = new Regex("^\\s*Packaged '([^']+)' → (.+?)\\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex CompileStarting = new Regex(@"^\s*Compiling '([^']+)' against SDK (.+?)\.\.\.\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex CompileSucceeded = new Regex(@"^\s*Model '([^']+)' compiled successfully\.", RegexOptions.CultureInvariant);
        private static readonly Regex CompileFailed = new Regex(@"^\s*Model '([^']+)' compilation failed with (\d+) error", RegexOptions.CultureInvariant);
        private static readonly Regex LabelsFailed = new Regex(@"^\s*Label compilation failed for model '([^']+)'", RegexOptions.CultureInvariant);
        private static readonly Regex BpFailed = new Regex(@"^\s*Best-practices check failed for '([^']+)'", RegexOptions.CultureInvariant);

        private static readonly Dictionary<string, Action<PacWho, string>> WhoLabels = new Dictionary<string, Action<PacWho, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Org ID"] = (w, v) => w.OrgId = v,
            ["Unique Name"] = (w, v) => w.UniqueName = v,
            ["Friendly Name"] = (w, v) => w.FriendlyName = v,
            ["Org URL"] = (w, v) => w.OrgUrl = v,
            ["User Email"] = (w, v) => w.UserEmail = v,
            ["User ID"] = (w, v) => w.UserId = v,
            ["Environment ID"] = (w, v) => w.EnvironmentId = v,
            ["ERP URL"] = (w, v) => w.ErpUrl = v,
            ["ERP Version"] = (w, v) => w.ErpVersion = v,
        };

        /// <summary>Parses the text output of <c>pac env who</c> (label: value lines).</summary>
        public static PacWho ParseWho(IEnumerable<string> lines)
        {
            var who = new PacWho();
            var any = false;
            foreach (var raw in lines ?? Enumerable.Empty<string>())
            {
                var line = raw.Trim();
                if (line.StartsWith("Connected as ", StringComparison.Ordinal))
                {
                    var value = line.Substring("Connected as ".Length).Trim();
                    var paren = value.IndexOf(" (", StringComparison.Ordinal);
                    who.ConnectedAs = paren > 0 ? value.Substring(0, paren) : value;
                    continue;
                }

                var colon = line.IndexOf(':');
                if (colon <= 0 || colon > 40)
                {
                    continue;
                }

                var label = line.Substring(0, colon).Trim();
                if (WhoLabels.TryGetValue(label, out var set))
                {
                    var value = line.Substring(colon + 1).Trim();
                    if (value.Length > 0)
                    {
                        set(who, value);
                        any = true;
                    }
                }
            }

            return any ? who : null;
        }

        /// <summary>
        /// Parses <c>pac auth list</c>. The table header is <c>Index Active Kind Name User Cloud Type Environment
        /// Environment Url [ERP URL]</c>; rows start with <c>[n]</c> and the active row has <c>*</c>. Columns are read
        /// at the header's offsets (names may contain spaces in other tools' profiles).
        /// </summary>
        public static List<PacProfile> ParseAuthList(IEnumerable<string> lines)
        {
            var result = new List<PacProfile>();
            var all = (lines ?? Enumerable.Empty<string>()).ToList();
            var headerIndex = all.FindIndex(l => Regex.IsMatch(l, @"^\s*Index\s+Active\s+Kind\s+Name\s+User", RegexOptions.CultureInvariant));
            if (headerIndex < 0)
            {
                return result;
            }

            var header = all[headerIndex];
            int Column(string name)
            {
                var match = Regex.Match(header, @"(?<=^|\s)" + Regex.Escape(name) + @"(?=\s|$)", RegexOptions.CultureInvariant);
                return match.Success ? match.Index : -1;
            }

            var columns = new[] { "Index", "Active", "Kind", "Name", "User", "Cloud", "Type", "Environment Url", "ERP URL" }
                .Select(n => (name: n, at: Column(n)))
                .Where(c => c.at >= 0)
                .OrderBy(c => c.at)
                .ToList();

            // "Environment" (friendly name) starts before "Environment Url": find the first standalone one.
            var friendly = Regex.Match(header, @"(?<=\s)Environment(?=\s{2,}|\s+Environment Url)", RegexOptions.CultureInvariant);
            if (friendly.Success)
            {
                columns.Add(("Environment", friendly.Index));
                columns = columns.OrderBy(c => c.at).ToList();
            }

            string Cell(string row, string name)
            {
                var i = columns.FindIndex(c => c.name == name);
                if (i < 0 || columns[i].at >= row.Length)
                {
                    return null;
                }

                var end = i + 1 < columns.Count ? Math.Min(columns[i + 1].at, row.Length) : row.Length;
                return row.Substring(columns[i].at, Math.Max(0, end - columns[i].at)).Trim();
            }

            foreach (var row in all.Skip(headerIndex + 1))
            {
                var index = Regex.Match(row, @"^\s*\[(\d+)\]", RegexOptions.CultureInvariant);
                if (!index.Success)
                {
                    continue;
                }

                var profile = new PacProfile
                {
                    Index = int.Parse(index.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                    Active = (Cell(row, "Active") ?? string.Empty).Contains("*"),
                    Name = Cell(row, "Name"),
                    User = Cell(row, "User"),
                    EnvironmentUrl = Cell(row, "Environment Url"),
                };

                // Fallback when the row is not aligned with the header: tokens separated by 2+ spaces.
                if (string.IsNullOrEmpty(profile.Name) || profile.Name.Contains(" "))
                {
                    var tokens = Regex.Split(row.Trim(), @"\s{2,}");
                    var nameToken = tokens.FirstOrDefault(t => UdeValidation.IsProfileName(t));
                    if (nameToken != null)
                    {
                        profile.Name = nameToken;
                    }
                }

                if (!profile.Active && Regex.IsMatch(row, @"^\s*\[\d+\]\s+\*", RegexOptions.CultureInvariant))
                {
                    profile.Active = true;
                }

                result.Add(profile);
            }

            return result;
        }

        /// <summary>Classifies one line of <c>pac package deploy/db-sync/compile</c> or <c>pac auth create --deviceCode</c>.</summary>
        public static PacEvent Classify(string line)
        {
            var text = (line ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return new PacEvent { Kind = PacEventKind.None };
            }

            if (text.StartsWith("Uploading package '", StringComparison.Ordinal) && text.EndsWith("to Dataverse...", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.UploadStarted, Value = text };
            }

            if (text.StartsWith("Deploy started. AsyncOperationId:", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.DeployStarted, Value = Guid.Match(text).Value };
            }

            if (text == "Waiting for deploy to complete...")
            {
                return new PacEvent { Kind = PacEventKind.DeployWaiting };
            }

            if (text == "Package deployed successfully" || text == "Package deployed successfully.")
            {
                return new PacEvent { Kind = PacEventKind.PackageDeployed };
            }

            if (text == "Deploy completed successfully.")
            {
                return new PacEvent { Kind = PacEventKind.DeploySucceeded };
            }

            if (text.StartsWith("Deploy failed:", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.DeployFailed, Value = text.Substring("Deploy failed:".Length).Trim() };
            }

            if (text.StartsWith("Database synchronization started. AsyncOperationId:", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.SyncStarted, Value = Guid.Match(text).Value };
            }

            if (text == "Waiting for database synchronization to complete..." || text.StartsWith("All models deployed. Running final database sync", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.SyncWaiting };
            }

            if (text == "Database synchronization completed successfully.")
            {
                return new PacEvent { Kind = PacEventKind.SyncSucceeded };
            }

            if (text.StartsWith("Database synchronization failed:", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.SyncFailed, Value = text.Substring("Database synchronization failed:".Length).Trim() };
            }

            if (text.StartsWith("Info: --release-type Release forces a full database sync", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.ReleaseForcesFullSync, Value = text };
            }

            var match = CompileStarting.Match(text);
            if (match.Success)
            {
                return new PacEvent { Kind = PacEventKind.CompileStarted, Value = match.Groups[1].Value, Extra = match.Groups[2].Value };
            }

            if (text.StartsWith("Compiling labels for model '", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.CompileLabels, Value = text };
            }

            if (text.StartsWith("Running best-practices check for model '", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.CompileBestPractices, Value = text };
            }

            match = CompileSucceeded.Match(text);
            if (match.Success)
            {
                return new PacEvent { Kind = PacEventKind.CompileSucceeded, Value = match.Groups[1].Value };
            }

            match = CompileFailed.Match(text);
            if (!match.Success)
            {
                match = LabelsFailed.Match(text);
            }

            if (!match.Success)
            {
                match = BpFailed.Match(text);
            }

            if (match.Success)
            {
                return new PacEvent { Kind = PacEventKind.CompileFailed, Value = match.Groups[1].Value, Extra = text };
            }

            match = Packaged.Match(text);
            if (match.Success)
            {
                return new PacEvent { Kind = PacEventKind.Packaged, Value = match.Groups[1].Value, Extra = match.Groups[2].Value.Trim().Trim('\'', '"') };
            }

            var device = DeviceCodeValue.Match(text);
            if (device.Success)
            {
                var url = DeviceUrl.Match(text);
                return new PacEvent { Kind = PacEventKind.DeviceCode, Value = device.Groups[1].Value, Extra = url.Success ? url.Value.TrimEnd('.', ',') : "https://microsoft.com/devicelogin" };
            }

            if (text.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("ERROR ", StringComparison.Ordinal))
            {
                return new PacEvent { Kind = PacEventKind.Error, Value = text };
            }

            return new PacEvent { Kind = PacEventKind.None, Value = text };
        }

        /// <summary>True when the output says the profile needs a new sign-in (expired or revoked tokens, MFA, consent).</summary>
        public static bool NeedsSignIn(IEnumerable<string> lines)
        {
            foreach (var line in lines ?? Enumerable.Empty<string>())
            {
                if (line.IndexOf("AADSTS", StringComparison.Ordinal) >= 0 ||
                    line.IndexOf("interaction_required", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("invalid_grant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("pac auth create", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("No profiles were found", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("re-authenticate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("token has expired", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The most useful error line of a failed run (an explicit failure line, else the last error, else the last line).</summary>
        public static string LastError(IEnumerable<string> lines)
        {
            var list = (lines ?? Enumerable.Empty<string>()).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            foreach (var line in Enumerable.Reverse(list))
            {
                var e = Classify(line);
                if (e.Kind == PacEventKind.DeployFailed || e.Kind == PacEventKind.SyncFailed || e.Kind == PacEventKind.CompileFailed)
                {
                    return line.Trim();
                }
            }

            var error = list.LastOrDefault(l => Classify(l).Kind == PacEventKind.Error || l.IndexOf("AADSTS", StringComparison.Ordinal) >= 0);
            return (error ?? list.LastOrDefault() ?? "PAC CLI ended without output.").Trim();
        }
    }
}
