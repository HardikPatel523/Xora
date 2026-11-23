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

        public MetadataModelBuilder(IProcessRunner runner, string msbuildPath, string buildProject = null)
        {
            this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
            msbuild = msbuildPath;
            this.buildProject = string.IsNullOrWhiteSpace(buildProject) ? LocateBuildProject() : buildProject;
        }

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
