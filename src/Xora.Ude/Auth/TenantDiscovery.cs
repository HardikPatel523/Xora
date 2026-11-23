using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Ude.Auth
{
    /// <summary>
    /// Finds the Entra tenant that owns a Dataverse environment without signing in: an anonymous request to the Web
    /// API is answered with <c>401</c> and <c>WWW-Authenticate: Bearer authorization_uri=https://login…/{tenant}/…</c>
    /// (Dataverse's documented authority discovery). The tenant comes from the environment itself, so it can be pinned
    /// and compared before every deployment.
    /// </summary>
    public interface ITenantDiscovery
    {
        Task<string> DiscoverTenantAsync(string environmentUrl, CancellationToken cancellationToken);
    }

    public sealed class TenantDiscovery : ITenantDiscovery
    {
        private static readonly Regex AuthorityTenant = new Regex(
            @"authorization_uri\s*=\s*""?https://[^/""\s]+/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };

        public async Task<string> DiscoverTenantAsync(string environmentUrl, CancellationToken cancellationToken)
        {
            if (!UdeValidation.TryNormalizeEnvironmentUrl(environmentUrl, out var url, out var error))
            {
                throw new ArgumentException(error);
            }

            using (var request = new HttpRequestMessage(HttpMethod.Get, url + "api/data/v9.2/"))
            {
                request.Headers.UserAgent.ParseAdd("Xora-UDE-Manager");
                using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.Unauthorized)
                    {
                        return null;
                    }

                    return ParseTenant(string.Join(",", response.Headers.WwwAuthenticate.Select(h => h.ToString())));
                }
            }
        }

        /// <summary>Extracts the tenant GUID from a <c>WWW-Authenticate</c> value. Public for tests.</summary>
        public static string ParseTenant(string header)
        {
            var match = AuthorityTenant.Match(header ?? string.Empty);
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }
    }
}
