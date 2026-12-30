using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xora.Ude.Pac;

namespace Xora.Ude.Packaging
{
    /// <summary>What is known about the compiled binaries of an installed package, read without changing anything.</summary>
    public sealed class InstalledPackageInfo
    {
        public string Package { get; set; }

        /// <summary>The packages folder (PackagesLocalDirectory) that holds the package and the packaging tools.</summary>
        public string PackagesRoot { get; set; }

        /// <summary>When the package's main assembly (<c>bin\Dynamics.AX.&lt;Package&gt;.dll</c>) was last built; null when never built.</summary>
        public DateTime? BuiltUtc { get; set; }

        /// <summary>Microsoft's model build (DynamicsSDK BuildMetadata.proj) is on this machine, so Xora builds before packaging.</summary>
        public bool CanBuild { get; set; }

        /// <summary>The newest metadata file of the package's models (the last saved change).</summary>
        public DateTime? ChangedUtc { get; set; }

        /// <summary>True when metadata was saved after the last build: the installed binaries are not the latest code.</summary>
        public bool Stale => BuiltUtc.HasValue && ChangedUtc.HasValue && ChangedUtc.Value > BuiltUtc.Value.AddSeconds(5);

        /// <summary>Why the package cannot be packaged here; null when it can.</summary>
        public string Problem { get; set; }

        public bool CanPackage => Problem == null;
    }

    /// <summary>
    /// The names a unified package shows on the environment (Package Deployer's name of import, long name and
    /// description, which Microsoft's <c>TemplatePackage.dll</c> reads from <c>PackageAssets\manifest.ppkg.json</c>).
    /// Without them every package carries Microsoft's sample names (<c>FinOpsCloudDevSamplePackage01</c>).
    /// </summary>
    public sealed class PackageLabel
    {
        /// <summary>Identifier-like name of the import: letters, digits and '_' only.</summary>
        public string Name { get; set; }

        public string LongName { get; set; }

        public string Description { get; set; }

        /// <summary>The label of a deployment from Xora: Xora_&lt;Package&gt;, "Xora - &lt;Model&gt;" and what was deployed.</summary>
        public static PackageLabel ForDeployment(string model, string package, DeploymentMode mode, DbSyncMode dbSync, string commit, string deploymentId)
        {
            var safe = new string((package ?? model ?? "Model").Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '_').ToArray());
            var parts = new List<string>
            {
                "Deployed from Xora",
                model == null || string.Equals(model, package, StringComparison.OrdinalIgnoreCase) ? "model " + package : "model " + model + " (package " + package + ")",
                mode == DeploymentMode.Full ? "full model" : mode == DeploymentMode.Incremental ? "incremental" : mode.ToString(),
                dbSync == DbSyncMode.None ? "no database sync" : dbSync == DbSyncMode.Module ? "model database sync" : "full database sync",
            };
            if (!string.IsNullOrWhiteSpace(commit))
            {
                parts.Add("commit " + (commit.Length > 10 ? commit.Substring(0, 10) : commit));
            }

            if (!string.IsNullOrWhiteSpace(deploymentId))
            {
                parts.Add("Xora deployment " + (deploymentId.Length > 8 ? deploymentId.Substring(0, 8) : deploymentId));
            }

            return new PackageLabel
            {
                Name = Truncate("Xora_" + safe, 100),
                LongName = Truncate("Xora - " + (model ?? package), 100),
                Description = Truncate(string.Join(", ", parts), 500),
            };
        }

        private static string Truncate(string value, int max) => value.Length > max ? value.Substring(0, max) : value;
    }

    /// <summary>
    /// Packages the compiled binaries of a model installed on this machine (PackagesLocalDirectory) into a Power
    /// Platform unified package, with Microsoft's own tools and in Microsoft's own order:
    /// <list type="number">
    /// <item>a runtime package per module and a deployable package: <c>CreatePackage.psm1</c> (<c>New-XppRuntimePackage</c>)
    /// and <c>Microsoft.Dynamics.AXCreateDeployablePackageBase.dll</c> (<c>CreateMetadataPackage</c>, <c>MergePackage</c>
    /// with <c>BaseMetadataDeployablePackage.zip</c>), exactly as <c>C:\DynamicsSDK\GeneratePackage.ps1</c> does;</item>
    /// <item>the conversion of that (Lifecycle Services format) package to a unified package:
    /// <c>ModelUtil.exe -convertToUnifiedPackage</c> (Microsoft's unified developer experience FAQ).</item>
    /// </list>
    /// The result is a Package Deployer package (<c>TemplatePackage.dll</c> + <c>PackageAssets</c>) for
    /// <c>pac package deploy --package TemplatePackage.dll</c>. Nothing is compiled: it packages what was last built, so
    /// <see cref="InstalledPackageInfo.Stale"/> warns when metadata changed after that build.
    /// </summary>
    public sealed class InstalledModelPackager
    {
        public const string TemplatePackage = "TemplatePackage.dll";

        private readonly IProcessRunner runner;

        public InstalledModelPackager(IProcessRunner runner)
        {
            this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
        }

        /// <summary>The packaging tools Microsoft installs in <c>PackagesLocalDirectory\Bin</c>.</summary>
        public static readonly string[] RequiredTools = { "CreatePackage.psm1", "Microsoft.Dynamics.AXCreateDeployablePackageBase.dll", "BaseMetadataDeployablePackage.zip", "ModelUtil.exe" };

        /// <summary>Reads the package's build state. Cheap enough for a workspace scan (file times only).</summary>
        public static InstalledPackageInfo Inspect(string packagesRoot, string package, IEnumerable<string> modelFolders = null, bool? canBuild = null)
        {
            var info = new InstalledPackageInfo { Package = package, PackagesRoot = packagesRoot, CanBuild = canBuild ?? MetadataModelBuilder.LocateBuildProject() != null };
            if (string.IsNullOrEmpty(packagesRoot) || !UdeValidation.IsModelName(package) || !Directory.Exists(Path.Combine(packagesRoot, package)))
            {
                info.Problem = "The package " + package + " is not installed in a packages folder on this machine.";
                return info;
            }

            var assembly = Path.Combine(packagesRoot, package, "bin", "Dynamics.AX." + package + ".dll");
            if (File.Exists(assembly))
            {
                info.BuiltUtc = File.GetLastWriteTimeUtc(assembly);
            }
            else if (!info.CanBuild)
            {
                info.Problem = "The package " + package + " has no compiled binaries (bin\\Dynamics.AX." + package + ".dll), and Microsoft's model build (DynamicsSDK) is not on this machine to build it.";
            }

            info.ChangedUtc = NewestMetadata(modelFolders ?? new[] { Path.Combine(packagesRoot, package) });

            var missing = RequiredTools.Where(t => !File.Exists(Path.Combine(packagesRoot, "Bin", t))).ToList();
            if (info.Problem == null && missing.Count > 0)
            {
                info.Problem = "Microsoft's packaging tools are not in " + Path.Combine(packagesRoot, "Bin") + " (missing " + string.Join(", ", missing) +
                               "). Packaging an installed model needs a development VM with the Finance and Operations deployment tools.";
            }

            return info;
        }

        private static DateTime? NewestMetadata(IEnumerable<string> folders)
        {
            DateTime? newest = null;
            foreach (var folder in folders.Where(Directory.Exists))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*.xml", SearchOption.AllDirectories))
                    {
                        // Only element and descriptor files: build logs and binaries live next to them.
                        if (file.IndexOf(@"\bin\", StringComparison.OrdinalIgnoreCase) >= 0 || file.IndexOf(@"\XppMetadata\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            Path.GetFileName(file).StartsWith("Build", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var time = File.GetLastWriteTimeUtc(file);
                        if (!newest.HasValue || time > newest.Value)
                        {
                            newest = time;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                }
            }

            return newest;
        }

        /// <summary>
        /// Builds the unified package for <paramref name="package"/> in <paramref name="outputFolder"/> (a folder Xora
        /// owns) and returns the path of its <c>TemplatePackage.dll</c>. <paramref name="onLine"/> receives the tools' output.
        /// Throws <see cref="PackagingException"/> with the tool's own error when a step fails.
        /// </summary>
        public async Task<string> BuildAsync(string packagesRoot, string package, string outputFolder, Action<string> onLine, Action<string> onStep, CancellationToken cancellationToken, PackageLabel label = null)
        {
            var info = Inspect(packagesRoot, package, canBuild: false);
            if (!info.CanPackage)
            {
                throw new PackagingException(info.Problem);
            }

            var bin = Path.Combine(packagesRoot, "Bin");
            var work = Path.Combine(outputFolder, "work");
            var runtime = Path.Combine(work, "runtime");
            var unified = Path.Combine(outputFolder, "unified");
            Directory.CreateDirectory(runtime);
            var lcs = Path.Combine(work, "AXDeployableRuntime_" + package + ".zip");
            var script = Path.Combine(work, "xora-package.ps1");
            File.WriteAllText(script, Script, new UTF8Encoding(true));

            // Microsoft's packaging expects a build drop. The installed package folder of a development VM is also a
            // workspace (.git, .claude, Visual Studio solutions under Projects), and New-XppRuntimePackage zips every
            // folder that is not a model: the package would carry source control and project files to the environment,
            // and ModelUtil fails on their long paths when it unpacks it under %TEMP%.
            var drop = Path.Combine(work, "drop", package);
            var left = RuntimeDrop.Stage(Path.Combine(packagesRoot, package), drop);
            if (left.Count > 0)
            {
                onLine?.Invoke("Not runtime content, left out of the package: " + string.Join(", ", left));
            }

            onStep?.Invoke("Creating the runtime and deployable package (CreatePackage.psm1)");
            var powershell = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            ProcessResult first;
            try
            {
                first = await runner.RunAsync(
                    new ProcessRequest
                    {
                        FileName = powershell,
                        Arguments = new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-PackagesRoot", packagesRoot, "-Package", package, "-PackageDrop", drop, "-RuntimeDir", runtime, "-Output", lcs },
                        WorkingDirectory = work,
                        Timeout = TimeSpan.FromMinutes(30),
                    },
                    onLine,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                RuntimeDrop.Remove(Path.Combine(work, "drop"));
            }

            if (first.TimedOut || first.ExitCode != 0 || !File.Exists(lcs))
            {
                throw new PackagingException("Creating the deployable package failed" + (first.TimedOut ? " (timed out)." : ": " + LastLine(first)));
            }

            onStep?.Invoke("Converting to a unified package (ModelUtil.exe -convertToUnifiedPackage)");
            var second = await runner.RunAsync(
                new ProcessRequest
                {
                    FileName = Path.Combine(bin, "ModelUtil.exe"),
                    Arguments = new[] { "-convertToUnifiedPackage", "-file=" + lcs, "-outputpath=" + unified },
                    WorkingDirectory = work,
                    Timeout = TimeSpan.FromMinutes(30),
                },
                onLine,
                cancellationToken).ConfigureAwait(false);
            var template = Path.Combine(unified, TemplatePackage);
            if (second.TimedOut || second.ExitCode != 0 || !File.Exists(template))
            {
                var text = string.Join("\n", second.Lines);
                var hint = text.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0
                    ? " The package holds more than one version of a model (Microsoft FAQ); rebuild the model and try again."
                    : LongPathIn(second.Lines) is string longPath
                        ? " The path is " + longPath.Length + " characters, over the Windows limit of 260: shorten the file or folder names in the package (ModelUtil unpacks it under %TEMP%)."
                        : string.Empty;
                throw new PackagingException("Converting to a unified package failed" + (second.TimedOut ? " (timed out)." : ": " + LastLine(second)) + hint);
            }

            var problem = CheckUnifiedPackage(template);
            if (problem != null)
            {
                throw new PackagingException(problem);
            }

            if (label != null && ApplyLabel(Path.Combine(unified, "PackageAssets", "manifest.ppkg.json"), label))
            {
                onLine?.Invoke("Package name on the environment: " + label.LongName + " (" + label.Name + ")");
            }

            return template;
        }

        /// <summary>
        /// Writes <paramref name="label"/> into <c>PackageDefinition</c> of a unified package's manifest.ppkg.json and
        /// keeps everything else. Returns false when there is no manifest or it is not the expected JSON (the package
        /// then keeps Microsoft's names; a label is never a reason to fail a deployment). Public for tests.
        /// </summary>
        public static bool ApplyLabel(string manifestPath, PackageLabel label)
        {
            if (label == null || !File.Exists(manifestPath))
            {
                return false;
            }

            try
            {
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                if (!(serializer.DeserializeObject(File.ReadAllText(manifestPath)) is Dictionary<string, object> manifest) ||
                    !(manifest.TryGetValue("PackageDefinition", out var value) && value is Dictionary<string, object> definition))
                {
                    return false;
                }

                definition["PackageName"] = label.Name;
                definition["PackageLongName"] = label.LongName;
                definition["PackageDescription"] = label.Description;
                File.WriteAllText(manifestPath, serializer.Serialize(manifest), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>A path of 248 characters or more in a "could not find a part of the path" error. Public for tests.</summary>
        public static string LongPathIn(IEnumerable<string> lines) =>
            (lines ?? Enumerable.Empty<string>())
                .Select(l => System.Text.RegularExpressions.Regex.Match(l ?? string.Empty, @"(?:part of the path|PathTooLong\w*:?|path)\s*'([^']+)'", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .Where(m => m.Success && m.Groups[1].Value.Length >= 248)
                .Select(m => m.Groups[1].Value)
                .FirstOrDefault();

        private static string LastLine(ProcessResult result) =>
            result.Lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "exit code " + result.ExitCode;

        /// <summary>A unified (Package Deployer) package: <c>TemplatePackage.dll</c> next to <c>PackageAssets</c>. Public for tests.</summary>
        public static string CheckUnifiedPackage(string templatePackagePath)
        {
            if (string.IsNullOrEmpty(templatePackagePath) || !File.Exists(templatePackagePath))
            {
                return "The unified package does not exist: " + templatePackagePath;
            }

            if (!string.Equals(Path.GetFileName(templatePackagePath), TemplatePackage, StringComparison.OrdinalIgnoreCase))
            {
                return "A unified package is deployed through its " + TemplatePackage + ".";
            }

            var assets = Path.Combine(Path.GetDirectoryName(templatePackagePath), "PackageAssets");
            if (!Directory.Exists(assets) || !Directory.EnumerateFiles(assets, "*.zip").Any())
            {
                return "The unified package has no PackageAssets folder with solution files next to " + TemplatePackage + ".";
            }

            return null;
        }

        /// <summary>
        /// One SHA-256 over every file of the unified package folder (relative path and content, in a stable order), so the
        /// same immutable package can be re-checked before each target. Public for tests.
        /// </summary>
        public static string HashFolder(string folder)
        {
            using (var sha = SHA256.Create())
            {
                var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    .Select(f => new { Full = f, Relative = f.Substring(folder.Length).TrimStart('\\', '/').Replace('\\', '/') })
                    .OrderBy(f => f.Relative, StringComparer.Ordinal);
                var buffer = new byte[81920];
                foreach (var file in files)
                {
                    var name = Encoding.UTF8.GetBytes(file.Relative.ToLowerInvariant() + "\0");
                    sha.TransformBlock(name, 0, name.Length, null, 0);
                    using (var stream = File.OpenRead(file.Full))
                    {
                        int read;
                        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            sha.TransformBlock(buffer, 0, read, null, 0);
                        }
                    }
                }

                sha.TransformFinalBlock(new byte[0], 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        /// <summary>
        /// The packaging script: Microsoft's calls from <c>C:\DynamicsSDK\GeneratePackage.ps1</c> for one package,
        /// with the kernel version from <c>AOSKernel.dll</c> as that script does. Windows PowerShell 5.1.
        /// </summary>
        public const string Script = @"param([string]$PackagesRoot, [string]$Package, [string]$PackageDrop, [string]$RuntimeDir, [string]$Output)
$ErrorActionPreference = 'Stop'
$bin = Join-Path $PackagesRoot 'Bin'
$kernel = Join-Path $bin 'AOSKernel.dll'
$version = if (Test-Path $kernel) { (Get-Item $kernel).VersionInfo.FileVersion } else { '7.0.0.0' }
Write-Output ""Xora: packaging $Package (platform $version) from $PackagesRoot""
Import-Module (Join-Path $bin 'CreatePackage.psm1') -Function New-XppRuntimePackage
$runtime = New-XppRuntimePackage -packageName $Package -packageDrop $PackageDrop -outputDir $RuntimeDir -metadataDir $PackagesRoot -packageVersion $version -binDir $bin -enforceVersionCheck $true
if (-not $runtime -or -not (Test-Path $runtime)) { throw ""The runtime package for $Package was not created."" }
Add-Type -Path (Join-Path $bin 'Microsoft.Dynamics.AXCreateDeployablePackageBase.dll')
$combined = Join-Path (Split-Path $Output) ""AXCombinedRuntime_$Package.zip""
[Microsoft.Dynamics.AXCreateDeployablePackageBase.BuildDeployablePackages]::CreateMetadataPackage($RuntimeDir, $combined)
$ok = [Microsoft.Dynamics.AXCreateDeployablePackageBase.BuildDeployablePackages]::MergePackage((Join-Path $bin 'BaseMetadataDeployablePackage.zip'), $combined, $Output, $true, [String]::Empty)
if (-not $ok -or -not (Test-Path $Output)) { throw 'Merging with BaseMetadataDeployablePackage.zip failed.' }
Write-Output ""Xora: deployable package $Output""
";
    }

    public sealed class PackagingException : Exception
    {
        public PackagingException(string message)
            : base(message)
        {
        }
    }
}
