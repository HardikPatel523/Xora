using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Ude.Pac;
using Xora.Ude.Packaging;

namespace Xora.Ude.Deployment
{
    public sealed class DeploymentRejectedException : Exception
    {
        public DeploymentRejectedException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Runs one deployment at a time: prepares a single immutable package (compiled once, or the chosen ZIP), then
    /// applies it to each target in order with that target's own provider and identity. Each target has its own result;
    /// the deployment succeeds only when every target reported a verified success. Everything is recorded in the
    /// local history as it happens.
    /// </summary>
    public sealed class DeploymentOrchestrator
    {
        public const string StagePackage = "package";
        public const string StageBuild = "build";

        private readonly UdeStore store;
        private readonly PacCli pac;
        private readonly IReadOnlyDictionary<string, IUdeDeploymentProvider> providers;
        private readonly InstalledModelPackager packager;
        private readonly object gate = new object();
        private CancellationTokenSource cancel;
        private DateTime lastSave;

        public DeploymentOrchestrator(UdeStore store, PacCli pac, IEnumerable<IUdeDeploymentProvider> providers, InstalledModelPackager packager = null)
        {
            this.store = store;
            this.pac = pac;
            this.providers = providers.ToDictionary(p => p.Method);
            this.packager = packager ?? new InstalledModelPackager(new ProcessRunner());
        }

        /// <summary>Builds models before their installed build is packaged (set by the Visual Studio side).</summary>
        public IModelBuilder Builder { get; set; }

        /// <summary>Installed models are always built before they are packaged. Public for tests.</summary>
        public static bool BuildsFirst(DeploymentRequest request) => BuildsFirst(request, Packaging.MetadataModelBuilder.LocateBuildProject() != null);

        /// <summary>Builds when Microsoft's model build is on the machine, or the model's project is in the open solution. Public for tests.</summary>
        public static bool BuildsFirst(DeploymentRequest request, bool modelBuildAvailable) =>
            request.Source == PackageSource.InstalledModel && request.Mode != DeploymentMode.SyncOnly &&
            (modelBuildAvailable || (request.ProjectFiles != null && request.ProjectFiles.Count > 0));

        /// <summary>Raised (on a worker thread) whenever the running record changes.</summary>
        public event Action<DeploymentRecord> Changed;

        public DeploymentRecord Current { get; private set; }

        public bool IsRunning { get; private set; }

        public IUdeDeploymentProvider Provider(string method) => providers.TryGetValue(method ?? DeploymentMethods.PacCli, out var p) ? p : null;

        /// <summary>
        /// Validates <paramref name="request"/> and starts it in the background. Throws <see cref="DeploymentRejectedException"/>
        /// (nothing started) when another deployment runs or the request is not valid.
        /// </summary>
        public DeploymentRecord Start(DeploymentRequest request)
        {
            var environments = store.LoadEnvironments();
            var settings = store.LoadSettings();
            var targets = Validate(request, environments, settings);

            lock (gate)
            {
                if (IsRunning)
                {
                    throw new DeploymentRejectedException("A deployment is already running. Wait for it to finish or cancel it.");
                }

                IsRunning = true;
                cancel = new CancellationTokenSource();
            }

            var method = targets[0].DeploymentMethod ?? DeploymentMethods.PacCli;
            var provider = providers[method];
            var record = new DeploymentRecord
            {
                Id = UdeValidation.NewId(),
                Model = request.Model,
                Modules = request.Modules.ToList(),
                Mode = request.Mode,
                DbSync = request.DbSync,
                Source = request.Source,
                Method = method,
                PackagePath = request.Source == PackageSource.ExistingPackage ? request.PackagePath : null,
                ProjectFile = request.ProjectFile,
                SourceCommit = request.SourceCommit,
                StartedUtc = DateTime.UtcNow,
                State = DeploymentState.Running,
                OwnerProcessId = System.Diagnostics.Process.GetCurrentProcess().Id,
            };

            if (method == DeploymentMethods.PacCli && Builder != null && BuildsFirst(request))
            {
                record.Stages.Add(new DeploymentStage
                {
                    Key = StageBuild,
                    Title = "Build " + (request.Package ?? request.Model),
                    State = StageState.Pending,
                });
            }

            if (method == DeploymentMethods.PacCli && request.Mode != DeploymentMode.SyncOnly)
            {
                record.Stages.Add(new DeploymentStage
                {
                    Key = StagePackage,
                    Title = request.Source == PackageSource.CompileSolution ? "Compile and package " + request.Model
                        : request.Source == PackageSource.InstalledModel ? "Package " + request.Package + " from the installed build"
                        : "Verify package",
                    State = StageState.Pending,
                });
            }

            foreach (var env in targets)
            {
                record.Targets.Add(new TargetResult
                {
                    EnvironmentId = env.Id,
                    EnvironmentName = env.DisplayName,
                    EnvironmentUrl = env.Url,
                    TenantId = env.TenantId,
                    Account = env.Account,
                    State = DeploymentState.Pending,
                    LogFile = store.NewLogFile(record.Id, env.DisplayName + "-" + env.Id.Substring(0, 6)),
                    Stages = provider.PlanStages(request).ToList(),
                });
            }

            Current = record;
            Save(record, true);
            var token = cancel.Token;
            Task.Run(() => RunAsync(record, request, targets, settings, provider, token));
            return record;
        }

        public void Cancel()
        {
            lock (gate)
            {
                cancel?.Cancel();
            }
        }

        /// <summary>Checks the request against the stored environments. Public for tests.</summary>
        public List<UdeEnvironment> Validate(DeploymentRequest request, List<UdeEnvironment> environments, UdeSettings settings)
        {
            if (request == null)
            {
                throw new DeploymentRejectedException("Nothing to deploy.");
            }

            if (request.TargetIds == null || request.TargetIds.Count == 0)
            {
                throw new DeploymentRejectedException("Select at least one environment.");
            }

            if (request.TargetIds.Distinct().Count() != request.TargetIds.Count)
            {
                throw new DeploymentRejectedException("An environment is selected twice.");
            }

            var targets = new List<UdeEnvironment>();
            foreach (var id in request.TargetIds)
            {
                var env = environments.FirstOrDefault(e => e.Id == id) ?? throw new DeploymentRejectedException("A selected environment no longer exists. Refresh and select again.");
                targets.Add(env);
            }

            if (targets.Select(t => t.DeploymentMethod ?? DeploymentMethods.PacCli).Distinct().Count() > 1)
            {
                throw new DeploymentRejectedException("The selected environments use different deployment methods (PAC CLI and Azure DevOps). Deploy them separately.");
            }

            var method = targets[0].DeploymentMethod ?? DeploymentMethods.PacCli;
            if (!providers.TryGetValue(method, out var provider))
            {
                throw new DeploymentRejectedException("Unknown deployment method " + method + ".");
            }

            foreach (var env in targets)
            {
                var capabilities = provider.GetCapabilities(env, settings);
                if (!capabilities.Available)
                {
                    throw new DeploymentRejectedException(env.DisplayName + ": " + capabilities.Reason);
                }

                if ((request.Mode == DeploymentMode.Incremental && !capabilities.Incremental) ||
                    (request.Mode == DeploymentMode.Full && !capabilities.Full) ||
                    (request.Mode == DeploymentMode.SyncOnly && !capabilities.SyncOnly))
                {
                    throw new DeploymentRejectedException(env.DisplayName + ": " + provider.DisplayName + " does not support " + request.Mode + " deployment.");
                }

                if (method == DeploymentMethods.PacCli && string.IsNullOrEmpty(env.ProfileName))
                {
                    throw new DeploymentRejectedException(env.DisplayName + ": sign in first.");
                }

                if (env.Status == ConnectionStatus.Error && !string.IsNullOrEmpty(env.StatusMessage) && env.StatusMessage.StartsWith("The environment now belongs to tenant", StringComparison.Ordinal))
                {
                    throw new DeploymentRejectedException(env.DisplayName + ": " + env.StatusMessage);
                }
            }

            if (!string.IsNullOrEmpty(request.Model) && !UdeValidation.IsModelName(request.Model))
            {
                throw new DeploymentRejectedException("The model name is not valid.");
            }

            if (request.DbSync == DbSyncMode.Module && (request.Modules.Count == 0 || request.Modules.Any(m => !UdeValidation.IsModelName(m))))
            {
                throw new DeploymentRejectedException("Model synchronization needs the module (package) names of the model.");
            }

            if (method == DeploymentMethods.PacCli && request.Mode != DeploymentMode.SyncOnly)
            {
                if (ReadinessService.UsesUnifiedPackage(request) && request.Mode == DeploymentMode.Incremental)
                {
                    throw new DeploymentRejectedException("A unified package is applied as a whole. Choose Full.");
                }

                if (request.Source == PackageSource.ExistingPackage)
                {
                    if (!UdeValidation.IsSafeLocalPath(request.PackagePath) || !File.Exists(request.PackagePath))
                    {
                        throw new DeploymentRejectedException("Choose the deployable package (.zip, or TemplatePackage.dll of a unified package) to deploy.");
                    }
                }
                else if (request.Source == PackageSource.InstalledModel)
                {
                    if (!UdeValidation.IsModelName(request.Package) || !UdeValidation.IsSafeLocalPath(request.PackagesRoot))
                    {
                        throw new DeploymentRejectedException("The model is not installed on this machine. Choose another package source.");
                    }

                    var installed = InstalledModelPackager.Inspect(request.PackagesRoot, request.Package);
                    if (!installed.CanPackage)
                    {
                        throw new DeploymentRejectedException(installed.Problem);
                    }
                }
                else
                {
                    if (!UdeValidation.IsModelName(request.Model))
                    {
                        throw new DeploymentRejectedException("Choose the model to compile.");
                    }

                    if (!UdeValidation.IsSafeLocalPath(request.SolutionRoot) || !File.Exists(Path.Combine(request.SolutionRoot, ".erp", "xpp.json")))
                    {
                        throw new DeploymentRejectedException("Compiling needs an X++ solution folder with .erp/xpp.json (pac package init --package-type erp).");
                    }
                }
            }

            return targets;
        }

        private async Task RunAsync(DeploymentRecord record, DeploymentRequest request, List<UdeEnvironment> targets, UdeSettings settings, IUdeDeploymentProvider provider, CancellationToken token)
        {
            string packagePath = null;
            string packageHash = null;
            try
            {
                var built = true;
                if (record.Stages.Any(s => s.Key == StageBuild))
                {
                    built = await BuildAsync(record, request, token).ConfigureAwait(false);
                }

                if (!built)
                {
                    foreach (var stage in record.Stages.Where(s => s.State == StageState.Pending))
                    {
                        stage.State = StageState.Skipped;
                    }

                    foreach (var target in record.Targets)
                    {
                        target.State = token.IsCancellationRequested ? DeploymentState.Canceled : DeploymentState.Skipped;
                        target.Error = "Not started: the model did not build.";
                        SkipAll(target);
                    }

                    return;
                }

                if (record.Stages.Any(s => s.Key == StagePackage))
                {
                    (packagePath, packageHash) = await PreparePackageAsync(record, request, targets[0], token).ConfigureAwait(false);
                    if (packagePath == null)
                    {
                        foreach (var target in record.Targets)
                        {
                            target.State = token.IsCancellationRequested ? DeploymentState.Canceled : DeploymentState.Skipped;
                            target.Error = "Not started: the package could not be prepared.";
                            SkipAll(target);
                        }

                        return;
                    }
                }

                var failed = false;
                for (var i = 0; i < record.Targets.Count; i++)
                {
                    var target = record.Targets[i];
                    if (token.IsCancellationRequested)
                    {
                        target.State = DeploymentState.Canceled;
                        target.Error = "Canceled before this environment started.";
                        SkipAll(target);
                        continue;
                    }

                    if (failed && request.StopOnFirstFailure)
                    {
                        target.State = DeploymentState.Skipped;
                        target.Error = "Not started because an earlier environment failed (stop on first failure).";
                        SkipAll(target);
                        continue;
                    }

                    // The same immutable artifact for every target: refuse if the file changed since it was hashed.
                    if (packagePath != null && PackageHash(packagePath) != packageHash)
                    {
                        target.State = DeploymentState.Failed;
                        target.Error = "The package file changed on disk after it was prepared. Nothing was deployed to this environment.";
                        SkipAll(target);
                        failed = true;
                        continue;
                    }

                    target.State = DeploymentState.Running;
                    target.StartedUtc = DateTime.UtcNow;
                    Save(record, true);
                    using (var log = new StreamWriter(target.LogFile, true, new System.Text.UTF8Encoding(false)))
                    {
                        var context = new TargetContext
                        {
                            Record = record,
                            Request = request,
                            Environment = targets[i],
                            Target = target,
                            Settings = settings,
                            PackagePath = packagePath,
                            PackageHash = packageHash,
                            Log = log,
                            Changed = () => Save(record, false),
                        };
                        context.WriteLog($"Xora UDE Manager — deployment {record.Id} to {targets[i].DisplayName} ({targets[i].Url}), tenant {targets[i].TenantId ?? "unknown"}");
                        context.WriteLog($"Model {request.Model ?? "-"} · mode {request.Mode} · database sync {request.DbSync}" + (packageHash != null ? " · package " + packagePath + " sha256 " + packageHash : string.Empty));
                        try
                        {
                            await provider.DeployAsync(context, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (target.State == DeploymentState.Running)
                            {
                                target.State = DeploymentState.Canceled;
                            }
                        }
                        catch (Exception ex) when (!(ex is OutOfMemoryException))
                        {
                            target.State = DeploymentState.Failed;
                            target.Error = ex.Message;
                            context.WriteLog("FAILED: " + ex);
                        }

                        if (target.State == DeploymentState.Running)
                        {
                            target.State = DeploymentState.Unknown; // a provider must decide; never assume success
                            target.Error = target.Error ?? "The provider did not report a result.";
                        }

                        context.WriteLog("Result: " + target.State + (target.Verified ? " (verified)" : string.Empty) + (target.Error != null ? " — " + target.Error : string.Empty));
                    }

                    target.EndedUtc = DateTime.UtcNow;
                    if (target.State == DeploymentState.Succeeded && target.Verified)
                    {
                        var now = DateTime.UtcNow;
                        store.UpdateEnvironment(target.EnvironmentId, e =>
                        {
                            e.LastDeploymentUtc = now;
                            e.LastUsedUtc = now;
                        });
                    }
                    else
                    {
                        failed = true;
                    }

                    Save(record, true);
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                record.Error = ex.Message;
            }
            finally
            {
                record.State = Aggregate(record);
                record.EndedUtc = DateTime.UtcNow;
                if (record.Error == null && record.State != DeploymentState.Succeeded)
                {
                    record.Error = record.Targets.FirstOrDefault(t => t.State != DeploymentState.Succeeded && t.Error != null)?.Error;
                }

                lock (gate)
                {
                    IsRunning = false;
                }

                Save(record, true);
            }
        }

        /// <summary>The overall state: success only if every target succeeded and was verified. Public for tests.</summary>
        public static DeploymentState Aggregate(DeploymentRecord record)
        {
            var targets = record.Targets;
            if (targets.Count > 0 && targets.All(t => t.State == DeploymentState.Succeeded && t.Verified))
            {
                return DeploymentState.Succeeded;
            }

            if (targets.Any(t => t.State == DeploymentState.Failed) || record.Stages.Any(s => s.State == StageState.Failed))
            {
                return DeploymentState.Failed;
            }

            if (targets.Any(t => t.State == DeploymentState.Unknown || (t.State == DeploymentState.Succeeded && !t.Verified)))
            {
                return DeploymentState.Unknown;
            }

            if (targets.Any(t => t.State == DeploymentState.Canceled))
            {
                return DeploymentState.Canceled;
            }

            return DeploymentState.Failed;
        }

        private async Task<(string path, string hash)> PreparePackageAsync(DeploymentRecord record, DeploymentRequest request, UdeEnvironment firstTarget, CancellationToken token)
        {
            var stage = record.Stages.First(s => s.Key == StagePackage);
            stage.State = StageState.Running;
            stage.StartedUtc = DateTime.UtcNow;
            Save(record, true);
            record.LogFile = record.LogFile ?? store.NewLogFile(record.Id, "package");
            string path;
            using (var log = new StreamWriter(record.LogFile, true, new System.Text.UTF8Encoding(false)))
            {
                void Write(string line)
                {
                    lock (log)
                    {
                        log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                        log.Flush();
                    }
                }

                try
                {
                    path = request.Source == PackageSource.CompileSolution
                        ? await CompileAsync(record, request, firstTarget, stage, Write, token).ConfigureAwait(false)
                        : request.Source == PackageSource.InstalledModel
                            ? await PackageInstalledAsync(record, request, stage, Write, token).ConfigureAwait(false)
                            : request.PackagePath;
                }
                catch (PackagingException ex)
                {
                    Write("FAILED: " + ex.Message);
                    return FailStage(record, stage, ex.Message);
                }
                catch (OperationCanceledException)
                {
                    return FailStage(record, stage, "Canceled.");
                }
                catch (PacCommandException ex)
                {
                    Write("FAILED: " + ex.Message);
                    return FailStage(record, stage, ex.Message);
                }

                if (path == null)
                {
                    return (null, null);
                }

                var problem = CheckPackage(path);
                if (problem != null)
                {
                    Write("FAILED: " + problem);
                    return FailStage(record, stage, problem);
                }

                stage.Detail = "Hashing " + Path.GetFileName(path) + "…";
                Save(record, true);
                var hash = await Task.Run(() => PackageHash(path), token).ConfigureAwait(false);
                record.PackagePath = path;
                record.PackageHash = hash;
                record.PackageBytes = PackageBytes(path);
                Write("Package " + path + " (" + record.PackageBytes + " bytes) sha256 " + hash);
                stage.State = StageState.Done;
                stage.EndedUtc = DateTime.UtcNow;
                stage.Detail = Path.GetFileName(path) + " · " + FormatBytes(record.PackageBytes) + " · sha256 " + hash.Substring(0, 12);
                Save(record, true);
                return (path, hash);
            }
        }

        /// <summary>Builds the model's projects in Visual Studio; nothing is packaged unless the build succeeded.</summary>
        private async Task<bool> BuildAsync(DeploymentRecord record, DeploymentRequest request, CancellationToken token)
        {
            var stage = record.Stages.First(s => s.Key == StageBuild);
            stage.State = StageState.Running;
            stage.StartedUtc = DateTime.UtcNow;
            stage.Detail = "Building…";
            record.LogFile = store.NewLogFile(record.Id, "package");
            Save(record, true);
            using (var log = new StreamWriter(record.LogFile, true, new System.Text.UTF8Encoding(false)))
            {
                void Write(string line)
                {
                    lock (log)
                    {
                        log.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                        log.Flush();
                    }
                }

                if (Builder == null)
                {
                    Write("FAILED: no build is available.");
                    FailStage(record, stage, "Building needs Visual Studio on a development VM.");
                    return false;
                }

                ModelBuildResult result;
                try
                {
                    result = await Builder.BuildAsync(request, Write, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    FailStage(record, stage, "Canceled.");
                    return false;
                }

                if (!result.Succeeded)
                {
                    Write("FAILED: " + result.Problem);
                    FailStage(record, stage, result.Problem);
                    return false;
                }

                Write("Build succeeded: " + result.Summary);
                stage.State = StageState.Done;
                stage.EndedUtc = DateTime.UtcNow;
                stage.Detail = result.Summary;
                Save(record, true);
                return true;
            }
        }

        private (string, string) FailStage(DeploymentRecord record, DeploymentStage stage, string error)
        {
            stage.State = StageState.Failed;
            stage.EndedUtc = DateTime.UtcNow;
            stage.Detail = error;
            record.Error = error;
            Save(record, true);
            return (null, null);
        }

        /// <summary>
        /// <c>pac package compile --package-type erp</c> once, under the first target's profile (the SDK registered for
        /// that environment), into a folder Xora owns, so the ZIP cannot change while it is being deployed.
        /// </summary>
        private async Task<string> CompileAsync(DeploymentRecord record, DeploymentRequest request, UdeEnvironment environment, DeploymentStage stage, Action<string> write, CancellationToken token)
        {
            var output = Path.Combine(store.Folder, "packages", record.Id);
            Directory.CreateDirectory(output);
            var args = new List<string> { "package", "compile", "--package-type", "erp", "--model", request.Model, "--solution-root", request.SolutionRoot, "--output", output };
            if (request.IncrementalCompile)
            {
                args.Add("--incremental");
            }

            string packaged = null;
            string failure = null;
            var result = await pac.WithProfileAsync(environment.ProfileName, "Compiling " + request.Model, () =>
                pac.RunAsync(
                    args,
                    line =>
                    {
                        write(line);
                        var e = PacOutput.Classify(line);
                        switch (e.Kind)
                        {
                            case PacEventKind.CompileStarted:
                                stage.Detail = "Compiling " + e.Value + " against SDK " + e.Extra;
                                break;
                            case PacEventKind.CompileLabels:
                                stage.Detail = "Compiling labels";
                                break;
                            case PacEventKind.CompileBestPractices:
                                stage.Detail = "Best-practices check";
                                break;
                            case PacEventKind.Packaged:
                                if (string.Equals(e.Value, request.Model, StringComparison.OrdinalIgnoreCase))
                                {
                                    packaged = e.Extra;
                                }

                                break;
                            case PacEventKind.CompileFailed:
                                failure = e.Extra;
                                break;
                            default:
                                return;
                        }

                        Save(record, false);
                    },
                    token,
                    TimeSpan.FromHours(2),
                    workingDirectory: request.SolutionRoot),
                token).ConfigureAwait(false);

            if (result.ExitCode != 0 || failure != null)
            {
                throw new PacCommandException(failure ?? PacOutput.LastError(result.Lines));
            }

            if (packaged == null || !File.Exists(packaged))
            {
                // PAC CLI did not name the ZIP: take the single ZIP it wrote into our own folder, never a guess elsewhere.
                var zips = Directory.GetFiles(output, "*.zip", SearchOption.AllDirectories);
                packaged = zips.Length == 1 ? zips[0] : null;
            }

            if (packaged == null)
            {
                throw new PacCommandException("The compile finished but no deployable package for " + request.Model + " was found in " + output + ".");
            }

            return packaged;
        }

        /// <summary>
        /// Packages the installed model's compiled binaries into a unified package in a folder Xora owns, with Microsoft's
        /// packaging tools (see <see cref="InstalledModelPackager"/>).
        /// </summary>
        private async Task<string> PackageInstalledAsync(DeploymentRecord record, DeploymentRequest request, DeploymentStage stage, Action<string> write, CancellationToken token)
        {
            var info = InstalledModelPackager.Inspect(request.PackagesRoot, request.Package);
            write("Packaging " + request.Package + " from " + request.PackagesRoot + (info.BuiltUtc.HasValue ? ", built " + info.BuiltUtc.Value.ToLocalTime().ToString("g") : string.Empty) +
                  (info.Stale ? " (WARNING: metadata changed after that build)" : string.Empty));
            var output = Path.Combine(store.Folder, "packages", record.Id);
            Directory.CreateDirectory(output);
            return await packager.BuildAsync(
                request.PackagesRoot,
                request.Package,
                output,
                write,
                step =>
                {
                    stage.Detail = step;
                    Save(record, false);
                },
                token,
                PackageLabel.ForDeployment(request.Model, request.Package, request.Mode, request.DbSync, request.SourceCommit, record.Id)).ConfigureAwait(false);
        }

        /// <summary>SHA-256 of the package: the file, or every file of a unified package's folder. Public for tests.</summary>
        public static string PackageHash(string path) =>
            ReadinessService.IsUnifiedPackage(path) ? InstalledModelPackager.HashFolder(Path.GetDirectoryName(path)) : UdeValidation.Sha256(path);

        private static long PackageBytes(string path) =>
            ReadinessService.IsUnifiedPackage(path)
                ? Directory.GetFiles(Path.GetDirectoryName(path), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
                : new FileInfo(path).Length;

        /// <summary>A deployable package must be a readable ZIP, or a unified package's TemplatePackage.dll. Public for tests.</summary>
        public static string CheckPackage(string path)
        {
            if (ReadinessService.IsUnifiedPackage(path))
            {
                return InstalledModelPackager.CheckUnifiedPackage(path);
            }

            if (!File.Exists(path))
            {
                return "The package file does not exist: " + path;
            }

            if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                return "The package must be a .zip deployable package.";
            }

            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    if (zip.Entries.Count == 0)
                    {
                        return "The package ZIP is empty.";
                    }
                }
            }
            catch (InvalidDataException)
            {
                return "The package is not a valid ZIP file.";
            }
            catch (IOException ex)
            {
                return "The package cannot be read: " + ex.Message;
            }

            return null;
        }

        public static string FormatBytes(long bytes) =>
            bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0") + " GB" :
            bytes >= 1L << 20 ? (bytes / (double)(1L << 20)).ToString("0.0") + " MB" :
            (bytes / 1024.0).ToString("0") + " KB";

        private static void SkipAll(TargetResult target)
        {
            foreach (var stage in target.Stages.Where(s => s.State == StageState.Pending || s.State == StageState.Running))
            {
                stage.State = StageState.Skipped;
            }
        }

        private void Save(DeploymentRecord record, bool force)
        {
            var now = DateTime.UtcNow;
            if (force || (now - lastSave).TotalMilliseconds > 1500)
            {
                lastSave = now;
                try
                {
                    store.SaveRecord(record);
                }
                catch (IOException)
                {
                    // History is best effort while running; the final save retries.
                }
            }

            Changed?.Invoke(record);
        }
    }
}
