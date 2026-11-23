using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Xora.Ude
{
    /// <summary>
    /// Validation of everything that reaches a command line or a URL. Values come from the page (untrusted) or from
    /// the store; nothing is passed to PAC CLI unless it matches these rules.
    /// </summary>
    public static class UdeValidation
    {
        /// <summary>Public, sovereign and government Dataverse host suffixes.</summary>
        private static readonly string[] DataverseSuffixes =
        {
            ".dynamics.com", ".dynamics.cn", ".microsoftdynamics.us", ".appsplatform.us", ".microsoftdynamics.de",
        };

        private static readonly Regex HostLabel = new Regex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);
        private static readonly Regex ModelNamePattern = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,127}$", RegexOptions.CultureInvariant);
        private static readonly Regex IdPattern = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private static readonly Regex GuidPattern = new Regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant);
        private static readonly Regex ProfilePattern = new Regex("^xora-[0-9a-f]{8,24}$", RegexOptions.CultureInvariant);
        private static readonly Regex PipelineValuePattern = new Regex(@"^[A-Za-z0-9_.:/\- ]{1,200}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Normalizes an environment URL to <c>https://host/</c>. Accepts a bare host. Only HTTPS Dataverse hosts are
        /// accepted, so a typo cannot send a sign-in or a deployment somewhere else.
        /// </summary>
        public static bool TryNormalizeEnvironmentUrl(string input, out string url, out string error)
        {
            url = null;
            error = null;
            var text = (input ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                error = "Enter the environment URL, for example https://contoso-dev.crm.dynamics.com.";
                return false;
            }

            if (text.Length > 300)
            {
                error = "The URL is too long.";
                return false;
            }

            if (!text.Contains("://"))
            {
                text = "https://" + text;
            }

            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            {
                error = "That is not a valid URL.";
                return false;
            }

            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "Only https:// environment URLs are accepted.";
                return false;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
            {
                error = "The URL must not contain credentials or a port.";
                return false;
            }

            var host = uri.Host.ToLowerInvariant();
            if (!DataverseSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal)) || host.Split('.').Any(l => !HostLabel.IsMatch(l)))
            {
                error = "Use the Dataverse URL of the environment (…crm.dynamics.com or a sovereign-cloud equivalent), as shown in the Power Platform admin center.";
                return false;
            }

            if (host.Contains(".operations.") || host.Contains(".axcloud.") || host.Contains(".sandbox.operations."))
            {
                error = "This looks like the Finance and Operations URL. Use the environment's Dataverse URL (…crm.dynamics.com); Xora finds the linked F&O URL itself.";
                return false;
            }

            url = "https://" + host + "/";
            return true;
        }

        public static bool IsModelName(string value) => !string.IsNullOrEmpty(value) && ModelNamePattern.IsMatch(value);

        public static bool IsId(string value) => !string.IsNullOrEmpty(value) && IdPattern.IsMatch(value);

        public static bool IsGuid(string value) => !string.IsNullOrEmpty(value) && GuidPattern.IsMatch(value);

        public static bool IsProfileName(string value) => !string.IsNullOrEmpty(value) && ProfilePattern.IsMatch(value);

        public static bool IsPipelineValue(string value) => !string.IsNullOrEmpty(value) && PipelineValuePattern.IsMatch(value);

        public static string NewId() => Guid.NewGuid().ToString("N");

        /// <summary>Profile name for an environment id: <c>xora-</c> + 12 hex (PAC CLI allows 30 characters).</summary>
        public static string ProfileNameFor(string environmentId) => "xora-" + environmentId.Substring(0, 12);

        /// <summary>
        /// A local file path that is safe to put on a command line: absolute, rooted on a local drive or UNC share,
        /// no quotes or control characters.
        /// </summary>
        public static bool IsSafeLocalPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.IndexOfAny(new[] { '"', '\r', '\n', '\0', '*', '?', '<', '>', '|' }) >= 0)
            {
                return false;
            }

            try
            {
                return Path.IsPathRooted(path) && Path.GetFullPath(path).Length > 3;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return false;
            }
        }

        public static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder();
            foreach (var c in name ?? "log")
            {
                builder.Append(invalid.Contains(c) || c == ' ' ? '_' : c);
            }

            return builder.Length == 0 ? "log" : builder.ToString(0, Math.Min(80, builder.Length));
        }

        public static string Sha256(string file)
        {
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
            using (var sha = SHA256.Create())
            {
                return string.Concat(sha.ComputeHash(stream).Select(b => b.ToString("x2")));
            }
        }

        /// <summary>Quotes one command-line argument for CreateProcess (MSVCRT rules).</summary>
        public static string QuoteArgument(string value)
        {
            if (value == null)
            {
                return "\"\"";
            }

            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            {
                return value;
            }

            var builder = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in value)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                }
                else
                {
                    builder.Append('\\', backslashes);
                }

                backslashes = 0;
                builder.Append(c);
            }

            builder.Append('\\', backslashes * 2);
            builder.Append('"');
            return builder.ToString();
        }
    }
}
