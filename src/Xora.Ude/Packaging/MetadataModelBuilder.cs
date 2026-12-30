using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xora.Ude.Deployment;
using Xora.Ude.Pac;

namespace Xora.Ude.Packaging
{
    /// <summary>
    /// Builds an installed package from the metadata store, without a Visual Studio project, with Microsoft's own model
    /// build: <c>&lt;DynamicsSDK&gt;\Metadata\BuildMetadata.proj</c> (X++ compiler, label compiler, report compiler and
    /// best-practice check, from <c>Microsoft.Dynamics.AX.Application.Build.targets</c>). Xora generates the same
    /// orchestrating project Microsoft's <c>GenerateProjFiles.ps1</c> writes (<c>ModuleToBuild</c> and the package's
    /// models joined with ';'), and passes the folders that a development VM leaves empty in the SDK registry key.
    /// </summary>
    public sealed class MetadataModelBuilder
    {
        private readonly IProcessRunner runner;
        private readonly string msbuild;
        private readonly string buildProject;
        private readonly IFileLockProbe locks;

        public MetadataModelBuilder(IProcessRunner runner, string msbuildPath, string buildProject = null, IFileLockProbe locks = null)
        {
            this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
            msbuild = msbuildPath;
            this.buildProject = string.IsNullOrWhiteSpace(buildProject) ? LocateBuildProject() : buildProject;
            this.locks = locks ?? FileLocks.Instance;
        }

        /// <summary>How long the build waits for another compile to release the package's files before it gives up.</summary>
        public TimeSpan LockWait { get; set; } = TimeSpan.FromMinutes(3);

        /// <summary>How often the lock check is repeated while it waits.</summary>
        public TimeSpan LockPoll { get; set; } = TimeSpan.FromSeconds(3);

        public string BuildProject => buildProject;

        public bool Available => !string.IsNullOrEmpty(msbuild) && File.Exists(msbuild) && !string.IsNullOrEmpty(buildProject) && File.Exists(buildProject);

        /// <summary><c>BuildMetadata.proj</c> from the SDK registry key (DynamicsSDK), else <c>C:\DynamicsSDK</c>.</summary>
        public static string LocateBuildProject()
        {
            var candidates = new List<string>();
            try
            {
                using (var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Dynamics\AX\7.0\SDK"))
                {
                    if (key?.GetValue("DynamicsSDK") is string sdk && !string.IsNullOrWhiteSpace(sdk))
                    {
                        candidates.Add(Path.Combine(sdk, "Metadata", "BuildMetadata.proj"));
                    }
                }
            }
            catch (Exception ex) when (ex is SecurityException || ex is UnauthorizedAccessException || ex is IOException)
            {
            }

            candidates.Add(@"C:\DynamicsSDK\Metadata\BuildMetadata.proj");
            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>The models of a package, from its descriptors.</summary>
        public static List<string> ModelsOf(string packagesRoot, string package)
        {
            var descriptors = Path.Combine(packagesRoot, package, "Descriptor");
            return Directory.Exists(descriptors)
                ? Directory.GetFiles(descriptors, "*.xml").Select(Path.GetFileNameWithoutExtension).Where(UdeValidation.IsModelName).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList()
                : new List<string>();
        }

        /// <summary>
        /// Waits until no process holds the package's compiled files (another compile of the same package, typically Visual
        /// Studio's Build models), so Xppc does not fail minutes later with "being used by another process".
        /// Returns null when the files are free, else the problem in words.
        /// </summary>
        private async Task<string> WaitForUnlockedAsync(string packagesRoot, string package, Action<string> log, CancellationToken cancellationToken)
        {
            var outputs = FileLocks.BuildOutputs(packagesRoot, package);
            var locked = locks.Locked(outputs);
            if (locked.Count == 0)
            {
                return null;
            }

            var holders = locks.Holders(locked);
            log?.Invoke(Files(locked) + " of " + package + " are in use" + (holders.Count > 0 ? " by " + string.Join(", ", holders) : string.Empty) +
                        ". Waiting up to " + Duration(LockWait) + " for them to be released before building.");
            var until = DateTime.UtcNow + LockWait;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(LockPoll, cancellationToken).ConfigureAwait(false);
                locked = locks.Locked(outputs);
                if (locked.Count == 0)
                {
                    log?.Invoke("The files of " + package + " were released; building.");
                    return null;
                }
            }

            return LockedMessage(package, locked, locks.Holders(locked), "before the build") + " Nothing was built, packaged or deployed.";
        }

        private static string LockedMessage(string package, IList<string> files, IList<string> holders, string when)
        {
            var who = holders.Count > 0 ? string.Join(", ", holders) : "another process";
            var compile = holders.Count == 0 || holders.Any(h => h.IndexOf("X++ compile", StringComparison.OrdinalIgnoreCase) >= 0 || h.IndexOf("MSBuild", StringComparison.OrdinalIgnoreCase) >= 0);
            return "The compiled files of " + package + " were in use " + when + " (" + Files(files) + ", held by " + who + "). " +
                   (compile
                       ? "A build of " + package + " is probably running in Visual Studio (Dynamics 365 › Build models): let it finish, then Retry. Do not build the same package in Visual Studio and Xora at the same time."
                       : "Close or stop it, then Retry.");
        }

        /// <summary>The files Xppc reported as "being used by another process". Public for tests.</summary>
        public static List<string> InUseFiles(IEnumerable<string> lines)
        {
            return (lines ?? Enumerable.Empty<string>())
                .Where(l => l != null && l.IndexOf("being used by another process", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(l => Regex.Match(l, @"cannot access the file '([^']+)'", RegexOptions.IgnoreCase))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string Files(IList<string> files) => Path.GetFileName(files[0]) + (files.Count > 1 ? " and " + (files.Count - 1) + " other file" + (files.Count > 2 ? "s" : string.Empty) : string.Empty);

        private static string Duration(TimeSpan span) => span.TotalMinutes >= 1 ? Math.Round(span.TotalMinutes) + " min" : Math.Round(span.TotalSeconds) + " s";

        /// <summary>The orchestrating project (same shape as Microsoft's Metadata_Project_Build.proj). Public for tests.</summary>
        public static string OrchestratingProject(string buildProject, string package, IEnumerable<string> models, string packagesRoot, string outputPath, string logPath)
        {
            string X(string value) => SecurityElement.Escape(value);
            return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<Project xmlns=""http://schemas.microsoft.com/developer/msbuild/2003"">
  <ItemGroup>
    <ProjectToBuildMetadata Include=""{X(buildProject)}"" />
  </ItemGroup>
  <PropertyGroup>
    <ModuleToBuild1>{X(package)}</ModuleToBuild1>
    <ModelsToBuild1>{X(string.Join(";", models))}</ModelsToBuild1>
  </PropertyGroup>
  <Target Name=""BuildModules"">
    <MSBuild Projects=""@(ProjectToBuildMetadata)"" ContinueOnError=""ErrorAndStop"" StopOnFirstFailure=""true"" Properties=""ModuleToBuild=$(ModuleToBuild1);ModelsToBuild=$(ModelsToBuild1);FrameworkDirectory={X(Path.Combine(packagesRoot, "Bin"))};MetadataDirectory={X(packagesRoot)};OutputPath={X(outputPath)};LogPath={X(logPath)}"" />
  </Target>
</Project>
";
        }

        public async Task<ModelBuildResult> BuildAsync(string packagesRoot, string package, string workFolder, Action<string> log, CancellationToken cancellationToken)
        {
            if (!Available)
            {
                return new ModelBuildResult { Problem = "Microsoft's model build (DynamicsSDK\\Metadata\\BuildMetadata.proj) or MSBuild was not found on this machine." };
            }

            var models = ModelsOf(packagesRoot, package);
            if (models.Count == 0)
            {
                return new ModelBuildResult { Problem = "The package " + package + " has no model descriptors in " + packagesRoot + "." };
            }

            var lockProblem = await WaitForUnlockedAsync(packagesRoot, package, log, cancellationToken).ConfigureAwait(false);
            if (lockProblem != null)
            {
                return new ModelBuildResult { Problem = lockProblem };
            }

            Directory.CreateDirectory(workFolder);
            var output = Path.Combine(workFolder, "output");
            var logs = Path.Combine(workFolder, "logs");
            Directory.CreateDirectory(output);
            Directory.CreateDirectory(logs);
            var project = Path.Combine(workFolder, "Xora_Model_Build.proj");
            File.WriteAllText(project, OrchestratingProject(buildProject, package, models, packagesRoot, output, logs), new UTF8Encoding(false));

            log?.Invoke("Building " + package + " (" + string.Join(", ", models) + ") with " + buildProject);
            var started = DateTime.UtcNow.AddSeconds(-2);
            var result = await runner.RunAsync(
                new ProcessRequest
                {
                    FileName = msbuild,
                    Arguments = new[] { project, "/nologo", "/nodeReuse:false", "/v:minimal", "/t:BuildModules" },
                    WorkingDirectory = workFolder,
                    Timeout = TimeSpan.FromHours(2),
                },
                log,
                cancellationToken).ConfigureAwait(false);

            // The build copies its outputs to OutputPath for build agents; the package folder itself is what Xora packages.
            try
            {
                Directory.Delete(output, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }

            var dll = Path.Combine(packagesRoot, package, "bin", "Dynamics.AX." + package + ".dll");
            var errors = result.Lines.Where(l => Regex.IsMatch(l, @"\berror\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(l, @"\b0 errors\b", RegexOptions.IgnoreCase)).ToList();
            if (result.TimedOut || result.ExitCode != 0)
            {
                var inUse = InUseFiles(result.Lines);
                if (inUse.Count > 0)
                {
                    return new ModelBuildResult { Problem = LockedMessage(package, inUse, locks.Holders(inUse), "during the build") + " Nothing was packaged or deployed. Build logs: " + logs };
                }

                var first = errors.FirstOrDefault() ?? result.Lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l));
                return new ModelBuildResult
                {
                    Problem = "The build of " + package + " failed" + (result.TimedOut ? " (timed out)" : string.Empty) + (first == null ? "." : ": " + first.Trim()) + " Nothing was packaged or deployed. Build logs: " + logs,
                };
            }

            if (!File.Exists(dll) || File.GetLastWriteTimeUtc(dll) < started)
            {
                return new ModelBuildResult { Problem = "The build reported success, but " + Path.GetFileName(dll) + " was not written. Nothing was packaged or deployed. Build logs: " + logs };
            }

            var warnings = result.Lines.Select(l => Regex.Match(l, @"Log contains \d+ fatals, \d+ errors, (\d+) warnings")).Where(m => m.Success).Sum(m => int.Parse(m.Groups[1].Value));
            return new ModelBuildResult { Succeeded = true, Summary = package + " built (compiler, labels, reports, best practices)" + (warnings > 0 ? ", " + warnings + " warnings" : string.Empty) };
        }
    }
}
