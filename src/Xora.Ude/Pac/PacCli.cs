using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Ude.Pac
{
    /// <summary>Where pac.exe was found (or why not).</summary>
    public sealed class PacInstallation
    {
        public string Path { get; set; }

        public string Version { get; set; }

        /// <summary><c>settings</c>, <c>msi</c>, <c>dotnet tool</c>, <c>vs code</c> or <c>PATH</c>.</summary>
        public string Source { get; set; }

        public bool Found => !string.IsNullOrEmpty(Path);

        public string Problem { get; set; }

        /// <summary>
        /// The Windows (.NET Framework) build, recognized by its <c>pac.exe.config</c>. Only that build runs Package Deployer:
        /// PAC CLI itself says "pac package deploy --package-type dataverse requires .NET Framework" (strings.json, 2.15.1).
        /// </summary>
        public bool IsWindowsBuild { get; set; }
    }

    /// <summary>
    /// Runs the Power Platform CLI (the documented, supported tool for UDE authentication and F&amp;O package deployment).
    /// <para>PAC CLI has one <i>active</i> auth profile per Windows user and no per-command profile option, so every
    /// operation that needs an identity runs under <see cref="WithProfileAsync{T}"/>: a cross-process gate (other Xora
    /// windows wait), select the environment's profile, run, restore the profile that was active before.</para>
    /// </summary>
    public sealed class PacCli : IDisposable
    {
        private readonly IProcessRunner runner;
        private readonly Func<string> configuredPath;
        private readonly string lockFile;
        private readonly SemaphoreSlim inProcess = new SemaphoreSlim(1, 1);
        private FileStream crossProcess;
        private PacInstallation installation;

        /// <param name="lockFolder">Folder of the cross-process lock file (an exclusively opened file is released by
        /// Windows even when Visual Studio crashes, unlike a named semaphore).</param>
        public PacCli(IProcessRunner runner, Func<string> configuredPath, string lockFolder)
        {
            this.runner = runner;
            this.configuredPath = configuredPath ?? (() => null);
            Directory.CreateDirectory(lockFolder);
            lockFile = System.IO.Path.Combine(lockFolder, "pac.lock");
        }

        /// <summary>Raised for every output line of every run (for the Xora output pane; never contains tokens).</summary>
        public event Action<string> Trace;

        /// <summary>True while an operation holds the gate (UI: "waiting for PAC CLI").</summary>
        public bool Busy { get; private set; }

        public string BusyWith { get; private set; }

        public PacInstallation Installation => installation ?? (installation = Locate(configuredPath()));

        public void ResetInstallation() => installation = null;

        /// <summary>
        /// Finds pac.exe: the configured path, the Windows MSI install (<c>%LOCALAPPDATA%\Microsoft\PowerAppsCLI</c>,
        /// newest version), the .NET tool, the Power Platform Tools VS Code extension, then PATH.
        /// </summary>
        public static PacInstallation Locate(string configured) => Locate(configured, null);

        /// <summary><paramref name="localAppData"/> replaces %LOCALAPPDATA% (tests).</summary>
        public static PacInstallation Locate(string configured, string localAppData)
        {
            var candidates = new List<(string path, string source)>();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (UdeValidation.IsSafeLocalPath(configured) && File.Exists(configured) && string.Equals(System.IO.Path.GetFileName(configured), "pac.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return Describe(configured, "settings");
                }

                return new PacInstallation { Problem = "The PAC CLI path in UDE Manager settings does not point to an existing pac.exe: " + configured };
            }

            var local = localAppData ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
            var msi = System.IO.Path.Combine(local, "Microsoft", "PowerAppsCLI");
            if (Directory.Exists(msi))
            {
                foreach (var folder in Directory.GetDirectories(msi, "Microsoft.PowerApps.CLI.*").OrderByDescending(VersionOf))
                {
                    candidates.Add((System.IO.Path.Combine(folder, "tools", "pac.exe"), "msi"));
                }
            }

            var profile = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            candidates.Add((System.IO.Path.Combine(profile, ".dotnet", "tools", "pac.exe"), "dotnet tool"));
            var roaming = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
            candidates.Add((System.IO.Path.Combine(roaming, "Code", "User", "globalStorage", "microsoft-isvexptools.powerplatform-vscode", "pac", "tools", "pac.exe"), "vs code"));

            foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';'))
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    try
                    {
                        candidates.Add((System.IO.Path.Combine(dir.Trim().Trim('"'), "pac.exe"), "PATH"));
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }

            foreach (var (path, source) in candidates)
            {
                if (File.Exists(path))
                {
                    return Describe(path, source);
                }
            }

            return new PacInstallation
            {
                Problem = "Power Platform CLI (pac) was not found. Use Install in UDE Manager (Windows build, per user, no administrator rights), install it from https://aka.ms/PowerAppsCLI, or set its path in UDE Manager settings.",
            };
        }

        private static PacInstallation Describe(string path, string source)
        {
            string version = null;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                version = string.IsNullOrEmpty(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
                var plus = version?.IndexOf('+') ?? -1;
                if (plus > 0)
                {
                    version = version.Substring(0, plus);
                }
            }
            catch (FileNotFoundException)
            {
            }

            return new PacInstallation { Path = path, Source = source, Version = version, IsWindowsBuild = File.Exists(path + ".config") };
        }

        private static Version VersionOf(string folder)
        {
            var name = System.IO.Path.GetFileName(folder).Substring("Microsoft.PowerApps.CLI.".Length);
            return Version.TryParse(name, out var v) ? v : new Version(0, 0);
        }

        /// <summary>Runs pac without an identity requirement (help, auth list). Does not take the gate.</summary>
        public Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, Action<string> onLine, CancellationToken cancellationToken, TimeSpan? timeout = null, bool showWindow = false, string workingDirectory = null)
        {
            var install = Installation;
            if (!install.Found)
            {
                throw new PacNotFoundException(install.Problem);
            }

            Trace?.Invoke("pac " + string.Join(" ", arguments.Select(UdeValidation.QuoteArgument)));
            return runner.RunAsync(
                new ProcessRequest
                {
                    FileName = install.Path,
                    Arguments = arguments,
                    ShowWindow = showWindow,
                    WorkingDirectory = workingDirectory,
                    Timeout = timeout ?? TimeSpan.FromMinutes(2),
                },
                line =>
                {
                    Trace?.Invoke(line);
                    onLine?.Invoke(line);
                },
                cancellationToken);
        }

        public async Task<List<PacProfile>> ListProfilesAsync(CancellationToken cancellationToken)
        {
            var result = await RunAsync(new[] { "auth", "list" }, null, cancellationToken).ConfigureAwait(false);
            return PacOutput.ParseAuthList(result.Lines);
        }

        /// <summary>
        /// Runs <paramref name="body"/> with <paramref name="profileName"/> as PAC CLI's active profile and restores the
        /// previously active one afterwards. Serialized across Visual Studio instances.
        /// </summary>
        public async Task<T> WithProfileAsync<T>(string profileName, string purpose, Func<Task<T>> body, CancellationToken cancellationToken)
        {
            if (!UdeValidation.IsProfileName(profileName))
            {
                throw new ArgumentException("Not a Xora profile name.", nameof(profileName));
            }

            await EnterAsync(purpose, cancellationToken).ConfigureAwait(false);
            PacProfile previous = null;
            try
            {
                var profiles = await ListProfilesAsync(cancellationToken).ConfigureAwait(false);
                if (!profiles.Any(p => p.Name == profileName))
                {
                    throw new PacProfileMissingException("The sign-in for this environment was removed from PAC CLI. Sign in again.");
                }

                previous = profiles.FirstOrDefault(p => p.Active);
                if (previous?.Name != profileName)
                {
                    var select = await RunAsync(new[] { "auth", "select", "--name", profileName }, null, cancellationToken).ConfigureAwait(false);
                    if (select.ExitCode != 0)
                    {
                        throw new PacCommandException("PAC CLI could not select the environment's profile: " + PacOutput.LastError(select.Lines));
                    }
                }

                return await body().ConfigureAwait(false);
            }
            finally
            {
                if (previous != null && previous.Name != profileName)
                {
                    await RestoreAsync(previous).ConfigureAwait(false);
                }

                Leave();
            }
        }

        /// <summary>Runs <paramref name="body"/> under the gate without selecting a profile (sign-in, delete).</summary>
        public async Task<T> ExclusiveAsync<T>(string purpose, Func<Task<T>> body, CancellationToken cancellationToken)
        {
            await EnterAsync(purpose, cancellationToken).ConfigureAwait(false);
            try
            {
                return await body().ConfigureAwait(false);
            }
            finally
            {
                Leave();
            }
        }

        private async Task RestoreAsync(PacProfile previous)
        {
            try
            {
                // By name when it has one (indexes shift when profiles are deleted), else by index.
                var args = !string.IsNullOrEmpty(previous.Name) && previous.Name.IndexOf(' ') < 0
                    ? new[] { "auth", "select", "--name", previous.Name }
                    : new[] { "auth", "select", "--index", previous.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                await RunAsync(args, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                Trace?.Invoke("Could not restore the previously active PAC CLI profile: " + ex.Message);
            }
        }

        private async Task EnterAsync(string purpose, CancellationToken cancellationToken)
        {
            await inProcess.WaitAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    crossProcess = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                    break;
                }
                catch (IOException)
                {
                    // Another Visual Studio runs PAC CLI for Xora; wait for it.
                }
                catch (UnauthorizedAccessException)
                {
                }

                try
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    inProcess.Release();
                    throw;
                }
            }

            Busy = true;
            BusyWith = purpose;
        }

        private void Leave()
        {
            Busy = false;
            BusyWith = null;
            crossProcess?.Dispose();
            crossProcess = null;
            inProcess.Release();
        }

        public void Dispose()
        {
            crossProcess?.Dispose();
            inProcess.Dispose();
        }
    }

    public class PacCommandException : Exception
    {
        public PacCommandException(string message)
            : base(message)
        {
        }
    }

    public sealed class PacNotFoundException : PacCommandException
    {
        public PacNotFoundException(string message)
            : base(message)
        {
        }
    }

    public sealed class PacProfileMissingException : PacCommandException
    {
        public PacProfileMissingException(string message)
            : base(message)
        {
        }
    }
}
