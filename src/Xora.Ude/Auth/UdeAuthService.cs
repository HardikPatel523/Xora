using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Ude.Pac;

namespace Xora.Ude.Auth
{
    /// <summary>Result of a real check against an environment.</summary>
    public sealed class ValidationResult
    {
        public ConnectionStatus Status { get; set; }

        public string Message { get; set; }

        public PacWho Who { get; set; }

        /// <summary>Tenant the environment reports now (anonymous discovery).</summary>
        public string TenantId { get; set; }

        /// <summary>True when the environment now reports a different tenant than the pinned one.</summary>
        public bool TenantChanged { get; set; }
    }

    /// <summary>
    /// Per-environment Microsoft identities through PAC CLI auth profiles: each environment gets its own profile
    /// (<c>xora-…</c>), created with an interactive Microsoft Entra sign-in (MFA and Conditional Access are handled by
    /// Microsoft's sign-in, never bypassed) or the device code flow. Tokens stay in PAC CLI's protected MSAL cache;
    /// Xora never sees, stores or logs them. The Visual Studio account is never used.
    /// </summary>
    public sealed class UdeAuthService
    {
        private readonly PacCli pac;
        private readonly ITenantDiscovery tenants;

        public UdeAuthService(PacCli pac, ITenantDiscovery tenants)
        {
            this.pac = pac;
            this.tenants = tenants;
        }

        /// <summary>
        /// Signs in for <paramref name="environment"/>: removes an older Xora profile of that environment, then runs
        /// <c>pac auth create --name … --environment …</c> (interactive: a PAC CLI window and the Microsoft sign-in
        /// appear; device code: <paramref name="onDeviceCode"/> gets the code and URL to show).
        /// </summary>
        public Task SignInAsync(UdeEnvironment environment, bool deviceCode, Action<string, string> onDeviceCode, CancellationToken cancellationToken)
        {
            var profile = environment.ProfileName;
            if (!UdeValidation.IsProfileName(profile) || !UdeValidation.TryNormalizeEnvironmentUrl(environment.Url, out var url, out var error))
            {
                throw new ArgumentException("Invalid environment.");
            }

            return pac.ExclusiveAsync("Signing in to " + environment.DisplayName, async () =>
            {
                await DeleteProfileUnlockedAsync(profile, cancellationToken).ConfigureAwait(false);
                var previous = (await pac.ListProfilesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(p => p.Active);
                var args = deviceCode
                    ? new[] { "auth", "create", "--name", profile, "--environment", url, "--deviceCode" }
                    : new[] { "auth", "create", "--name", profile, "--environment", url };
                var result = await pac.RunAsync(
                    args,
                    line =>
                    {
                        var e = PacOutput.Classify(line);
                        if (e.Kind == PacEventKind.DeviceCode)
                        {
                            onDeviceCode?.Invoke(e.Value, e.Extra);
                        }
                    },
                    cancellationToken,
                    TimeSpan.FromMinutes(15),
                    showWindow: !deviceCode).ConfigureAwait(false);

                if (result.ExitCode != 0 || result.TimedOut)
                {
                    throw new PacCommandException(result.TimedOut ? "The sign-in was not completed within 15 minutes." : "Sign-in failed: " + PacOutput.LastError(result.Lines));
                }

                var profiles = await pac.ListProfilesAsync(cancellationToken).ConfigureAwait(false);
                if (!profiles.Any(p => p.Name == profile))
                {
                    throw new PacCommandException("PAC CLI reported success but the profile is not listed. Try again.");
                }

                // pac auth create makes the new profile active; give the developer's own active profile back.
                if (previous != null && !string.IsNullOrEmpty(previous.Name) && previous.Name.IndexOf(' ') < 0 && profiles.Any(p => p.Name == previous.Name))
                {
                    await pac.RunAsync(new[] { "auth", "select", "--name", previous.Name }, null, cancellationToken).ConfigureAwait(false);
                }

                return true;
            }, cancellationToken);
        }

        /// <summary>
        /// Checks the environment for real: <c>pac env who</c> with the environment's own profile (identity, org,
        /// linked F&amp;O URL and version) plus anonymous tenant discovery. A sign-in alone does not prove permissions;
        /// the developer's role is proven only by a successful deployment.
        /// </summary>
        public async Task<ValidationResult> ValidateAsync(UdeEnvironment environment, CancellationToken cancellationToken)
        {
            if (!UdeValidation.TryNormalizeEnvironmentUrl(environment.Url, out var url, out var error))
            {
                return new ValidationResult { Status = ConnectionStatus.Error, Message = error };
            }

            var result = new ValidationResult();
            try
            {
                result.TenantId = await tenants.DiscoverTenantAsync(url, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return new ValidationResult { Status = ConnectionStatus.Error, Message = "The environment could not be reached: " + (ex.InnerException?.Message ?? ex.Message) };
            }

            if (!string.IsNullOrEmpty(environment.TenantId) && !string.IsNullOrEmpty(result.TenantId) &&
                !string.Equals(environment.TenantId, result.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                result.Status = ConnectionStatus.Error;
                result.TenantChanged = true;
                result.Message = $"The environment now belongs to tenant {result.TenantId}, not {environment.TenantId} as registered. Deployment is blocked; re-register the environment if this is expected.";
                return result;
            }

            if (string.IsNullOrEmpty(environment.ProfileName))
            {
                result.Status = ConnectionStatus.AuthenticationRequired;
                result.Message = "Sign in to this environment.";
                return result;
            }

            try
            {
                var who = await pac.WithProfileAsync(environment.ProfileName, "Checking " + environment.DisplayName, async () =>
                {
                    var run = await pac.RunAsync(new[] { "env", "who", "--environment", url }, null, cancellationToken, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
                    if (run.ExitCode != 0)
                    {
                        return (who: (PacWho)null, run);
                    }

                    return (who: PacOutput.ParseWho(run.Lines), run);
                }, cancellationToken).ConfigureAwait(false);

                if (who.who == null)
                {
                    var needsSignIn = PacOutput.NeedsSignIn(who.run.Lines);
                    result.Status = needsSignIn ? ConnectionStatus.AuthenticationRequired : ConnectionStatus.Error;
                    result.Message = needsSignIn ? "The sign-in expired or needs another step (MFA, consent). Sign in again." : PacOutput.LastError(who.run.Lines);
                    return result;
                }

                result.Who = who.who;
                if (!string.IsNullOrEmpty(who.who.OrgUrl) && UdeValidation.TryNormalizeEnvironmentUrl(who.who.OrgUrl, out var reported, out _) &&
                    !string.Equals(reported, url, StringComparison.OrdinalIgnoreCase))
                {
                    result.Status = ConnectionStatus.Error;
                    result.Message = "PAC CLI answered for " + reported + " instead of " + url + ". Sign in again.";
                    return result;
                }

                result.Status = ConnectionStatus.Connected;
                result.Message = string.IsNullOrEmpty(who.who.ErpUrl)
                    ? "Connected. PAC CLI reports no linked Finance and Operations environment; this is not a UDE, or the link is not provisioned yet."
                    : "Connected.";
                return result;
            }
            catch (PacProfileMissingException ex)
            {
                return new ValidationResult { Status = ConnectionStatus.AuthenticationRequired, Message = ex.Message, TenantId = result.TenantId };
            }
            catch (PacCommandException ex)
            {
                return new ValidationResult { Status = ConnectionStatus.Error, Message = ex.Message, TenantId = result.TenantId };
            }
        }

        /// <summary>Removes the environment's PAC CLI profile (its cached tokens go with it).</summary>
        public Task RemoveProfileAsync(string profileName, CancellationToken cancellationToken)
        {
            if (!UdeValidation.IsProfileName(profileName))
            {
                return Task.CompletedTask;
            }

            return pac.ExclusiveAsync("Removing sign-in", () => DeleteProfileUnlockedAsync(profileName, cancellationToken), cancellationToken);
        }

        private async Task<bool> DeleteProfileUnlockedAsync(string profileName, CancellationToken cancellationToken)
        {
            // pac auth delete takes an index; re-list before each delete because indexes shift.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var existing = (await pac.ListProfilesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(p => p.Name == profileName);
                if (existing == null)
                {
                    return true;
                }

                await pac.RunAsync(new[] { "auth", "delete", "--index", existing.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) }, null, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }
    }
}
