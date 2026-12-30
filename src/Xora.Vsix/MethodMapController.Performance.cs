using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Xora.Analysis.Performance;
using Xora.Environment;
using Xora.Metadata;
using Xora.Navigation;
using Xora.Visualization;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>Performance Lens: model scan, findings, trace import (all local, read-only).</summary>
    internal sealed partial class MethodMapController
    {
        private const string SampleTraceRelativePath = @"samples\xora-trace-sample.csv";
        private readonly SemaphoreSlim metadataGate = new SemaphoreSlim(1, 1);
        private MetadataSession metadataSession;
        private CancellationTokenSource perfCts = new CancellationTokenSource();
        private CancellationTokenSource traceCts = new CancellationTokenSource();
        private PerformanceScanResult lastScan;
        private TraceImportResult lastTrace;

        /// <summary>Metadata-only session: environment, model catalog, element locator. No database connection.</summary>
        private sealed class MetadataSession
        {
            public string Signature { get; set; }

            public DevelopmentEnvironment Environment { get; set; }

            public ModelCatalog Catalog { get; set; }

            public ElementFileLocator Locator { get; set; }

            public Xora.Analysis.Models.ModelDependencyService Dependencies { get; set; }
        }

        private async Task<MetadataSession> GetMetadataAsync(bool reload, CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var overrides = package.Options.ToOverrides();
            var signature = package.Options.EnvironmentSignature;
            await metadataGate.WaitAsync(cancellationToken);
            try
            {
                if (!reload && metadataSession != null && metadataSession.Signature == signature)
                {
                    return metadataSession;
                }

                metadataSession = await Task.Run(() =>
                {
                    var watch = Stopwatch.StartNew();
                    var environment = EnvironmentDetector.Detect(overrides);
                    var catalog = ModelCatalog.Load(environment.MetadataRoots);
                    XoraLog.Info($"Metadata: {environment.Kind} roots={string.Join(";", environment.MetadataRoots)} packages={catalog.Packages.Count} issues={catalog.Issues.Count}; {watch.ElapsedMilliseconds} ms");
                    return new MetadataSession { Signature = signature, Environment = environment, Catalog = catalog, Locator = new ElementFileLocator(catalog) };
                }, cancellationToken);
                return metadataSession;
            }
            finally
            {
                metadataGate.Release();
            }
        }

        /// <summary>Extensions › Xora › Performance Lens (Command Window: <c>Xora.PerformanceLens [project | model name]</c>).</summary>
        public async Task ShowPerformanceLensAsync(string arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            Post(new Dictionary<string, object> { ["type"] = "perfOpen" });
            await PerfInitAsync();
            arguments = (arguments ?? string.Empty).Trim();
            if (arguments.Length == 0)
            {
                return;
            }

            var projectOnly = string.Equals(arguments, "project", StringComparison.OrdinalIgnoreCase);
            await PerfScanAsync(new BridgeMessage { Type = "perfScan", ProjectOnly = projectOnly, Model = projectOnly ? null : arguments });
        }

        private void OnPerformanceMessage(BridgeMessage message)
        {
            switch (message.Type)
            {
                case "perfInit":
                    _ = package.JoinableTaskFactory.RunAsync(PerfInitAsync);
                    break;
                case "perfScan":
                    _ = package.JoinableTaskFactory.RunAsync(() => PerfScanAsync(message));
                    break;
                case "perfCancel":
                    perfCts.Cancel();
                    break;
                case "traceImport":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceImportAsync(message.Sample));
                    break;
                case "traceCancel":
                    traceCts.Cancel();
                    break;
            }
        }

        /// <summary>Installed models (custom first) and the active project's model, so the page can show the scope before scanning.</summary>
        private async Task PerfInitAsync()
        {
            try
            {
                var metadata = await GetMetadataAsync(false, package.DisposalToken);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var active = ProjectAccess.GetActiveD365Project();
                var scope = PerformanceScope.Resolve(metadata.Catalog, active.Project, null, null, false);
                Post(new Dictionary<string, object>
                {
                    ["type"] = "perfContext",
                    ["models"] = PerformancePayload.Models(metadata.Catalog),
                    ["project"] = ProjectPayload(active),
                    ["scope"] = PerformancePayload.Scope(scope),
                    ["metadata"] = MetadataPayload(metadata),
                    ["hasScan"] = lastScan != null,
                    ["hasTrace"] = lastTrace != null,
                });
                XoraLog.Info($"Performance Lens: active project {active.Project?.ProjectName ?? "(none: " + active.Problem + ")"} via {active.Source}; scope {scope.Model ?? scope.Problem}");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                await ReportErrorAsync("Could not read the installed models", ex, toast: true);
            }
        }

        private async Task PerfScanAsync(BridgeMessage message)
        {
            perfCts.Cancel();
            perfCts = new CancellationTokenSource();
            var token = perfCts.Token;
            try
            {
                var metadata = await GetMetadataAsync(false, token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var active = ProjectAccess.GetActiveD365Project();
                var scope = PerformanceScope.Resolve(metadata.Catalog, active.Project, message.Package, message.Model, message.ProjectOnly);
                if (!scope.Resolved)
                {
                    Post(new Dictionary<string, object> { ["type"] = "perfResult", ["error"] = scope.Problem, ["needsModel"] = true, ["scope"] = PerformancePayload.Scope(scope) });
                    return;
                }

                var request = PerformanceScope.ToRequest(scope, active.Project);
                request.PerformanceRules = message.PerformanceRules;
                request.CollectInventory = message.UnusedCode;
                Post(new Dictionary<string, object> { ["type"] = "perfProgress", ["done"] = 0, ["total"] = 0 });
                var lastPost = Stopwatch.StartNew();
                var progress = new Progress<ScanProgress>(p =>
                {
                    // Progress<T> reports on the UI thread (captured context); throttle to keep the page responsive.
                    if (lastPost.ElapsedMilliseconds < 150 && p.Done != p.Total)
                    {
                        return;
                    }

                    lastPost.Restart();
                    Post(new Dictionary<string, object> { ["type"] = "perfProgress", ["done"] = p.Done, ["total"] = p.Total, ["current"] = p.Current, ["phase"] = p.Phase });
                });
                var repository = new AxMetadataRepository(metadata.Catalog);
                var result = await Task.Run(() => new PerformanceLensService().Scan(request, repository, progress, token), token);
                if (message.UnusedCode && !result.Cancelled)
                {
                    await FindUnusedCodeAsync(result, repository, progress, token);
                }

                lastScan = result;
                if (lastTrace != null)
                {
                    TraceCorrelation.Attach(result.Findings, lastTrace);
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(PerformancePayload.Scan(result, scope));
                XoraLog.Info($"Performance Lens {result.Scope}: {result.Findings.Count} findings, {result.Gaps.Count} gaps, {result.FilesScanned} files, {result.MethodsScanned} methods, " +
                             $"{result.SelectsAnalyzed}/{result.SelectsFound} selects, rules={result.PerformanceRulesRun}, cancelled={result.Cancelled}, {result.ElapsedMilliseconds} ms" +
                             (result.Unused == null ? string.Empty : $"; unused code: available={result.Unused.Available}, {result.Unused.MethodsChecked} methods, {result.Unused.MethodsExcluded} excluded, {result.Unused.ElapsedMilliseconds} ms"));
            }
            catch (OperationCanceledException)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "perfResult", ["error"] = "Scan cancelled.", ["cancelled"] = true });
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Error("Performance Lens scan failed", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "perfResult", ["error"] = "The scan failed: " + ex.Message });
            }
        }

        /// <summary>Unused code: needs the cross-reference database; without it the result says why instead of failing the scan.</summary>
        private async Task FindUnusedCodeAsync(PerformanceScanResult result, AxMetadataRepository repository, IProgress<ScanProgress> progress, CancellationToken token)
        {
            var current = await GetSessionAsync(token);
            if (!current.Status.Available)
            {
                result.Unused = new UnusedCodeSummary
                {
                    Available = false,
                    Problem = "Unused code needs the cross-reference database, which is unavailable (" + (current.Status.Error ?? "not configured") +
                              "). Check that SQL Server / LocalDB is running, or set an override in Tools › Options › Xora.",
                };
                return;
            }

            var service = new UnusedCodeService(current.Xref, current.Catalog, repository);
            await Task.Run(() => service.AnalyzeAsync(result, progress, token), token);
        }

        /// <summary>Extensions › Xora › Find Unused Code (Command Window: <c>Xora.FindUnusedCode [project | model name]</c>).</summary>
        public async Task ShowUnusedCodeAsync(string arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            Post(new Dictionary<string, object> { ["type"] = "perfOpen", ["preset"] = "unused" });
            await PerfInitAsync();
            arguments = (arguments ?? string.Empty).Trim();
            if (arguments.Length == 0)
            {
                return;
            }

            var projectOnly = string.Equals(arguments, "project", StringComparison.OrdinalIgnoreCase);
            await PerfScanAsync(new BridgeMessage { Type = "perfScan", ProjectOnly = projectOnly, Model = projectOnly ? null : arguments, PerformanceRules = false, UnusedCode = true });
        }

        private async Task TraceImportAsync(bool sample, string path = null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            string file;
            if (sample)
            {
                file = Path.Combine(ExtensionFolder, SampleTraceRelativePath);
            }
            else if (!string.IsNullOrEmpty(path))
            {
                file = path;
            }
            else
            {
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Import a trace",
                    Filter = "Traces (*.etl;*.csv)|*.etl;*.csv|D365 F&O trace (*.etl)|*.etl|Xora trace CSV (*.csv)|*.csv|All files (*.*)|*.*",
                    CheckFileExists = true,
                    Multiselect = false,
                };
                if (dialog.ShowDialog() != true)
                {
                    Post(new Dictionary<string, object> { ["type"] = "traceProgress", ["fraction"] = 1.0 }); // nothing chosen
                    return;
                }

                file = dialog.FileName;
            }

            traceCts.Cancel();
            traceCts = new CancellationTokenSource();
            var token = traceCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "traceProgress", ["fraction"] = 0.0, ["file"] = Path.GetFileName(file) });
            try
            {
                var metadata = await GetMetadataAsync(false, token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token); // progress reports post on the UI thread
                var lastPost = Stopwatch.StartNew();
                var progress = new Progress<double>(fraction =>
                {
                    if (lastPost.ElapsedMilliseconds >= 150 || fraction >= 1)
                    {
                        lastPost.Restart();
                        Post(new Dictionary<string, object> { ["type"] = "traceProgress", ["fraction"] = fraction, ["file"] = Path.GetFileName(file) });
                    }
                });
                var watch = Stopwatch.StartNew();
                var isEtl = string.Equals(Path.GetExtension(file), ".etl", StringComparison.OrdinalIgnoreCase);
                TraceImportResult result;
                if (isEtl)
                {
                    result = await ImportEtlAsync(file, metadata, progress, token);
                }
                else
                {
                    CloseTrace();
                    var resolver = new TraceNameResolver(new AxMetadataRepository(metadata.Catalog));
                    result = await Task.Run(() => TraceCsvParser.ParseFile(file, resolver.Resolve, progress, token), token);
                }

                lastTrace = result;
                var matched = lastScan == null ? 0 : TraceCorrelation.Attach(lastScan.Findings, result);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var payload = PerformancePayload.Trace(result, sample, matched);
                payload["explorer"] = isEtl;
                Post(payload);
                if (isEtl && explorer != null)
                {
                    Post(TracePayload.Index(explorer, matched));
                }

                if (lastScan != null)
                {
                    Post(PerformancePayload.ObservedByFinding(lastScan.Findings));
                }

                XoraLog.Info($"Trace {Path.GetFileName(file)}: {result.Rows} rows ({(result.PreAggregated ? "pre-aggregated" : "events")}), {result.Xpp.Count} X++ / {result.Sql.Count} SQL hotspots, " +
                             $"{result.Xpp.Count(h => h.Resolution?.Status == "resolved")} resolved, {matched} findings matched, {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "traceResult", ["error"] = "Import cancelled.", ["file"] = Path.GetFileName(file) });
            }
            catch (Exception ex) when (ex is TraceFormatException || ex is IOException || ex is UnauthorizedAccessException || ex is System.Text.DecoderFallbackException || ex is PlatformNotSupportedException)
            {
                XoraLog.Warn("Trace import failed: " + ex.Message);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "traceResult", ["error"] = ex.Message, ["file"] = Path.GetFileName(file) });
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Error("Trace import failed", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "traceResult", ["error"] = "The trace could not be imported: " + ex.Message, ["file"] = Path.GetFileName(file) });
            }
        }

        private static Dictionary<string, object> ProjectPayload(ActiveProjectInfo active) => new Dictionary<string, object>
        {
            ["name"] = active.Project?.ProjectName,
            ["file"] = active.File,
            ["source"] = active.Source,
            ["model"] = active.Project?.Model,
            ["elements"] = active.Project?.Elements.Count ?? 0,
            ["problem"] = active.Problem,
        };

        private static Dictionary<string, object> MetadataPayload(MetadataSession metadata) => new Dictionary<string, object>
        {
            ["kind"] = metadata.Environment.Kind.ToString(),
            ["roots"] = metadata.Catalog.Roots,
            ["missingRoots"] = metadata.Catalog.MissingRoots,
            ["packages"] = metadata.Catalog.Packages.Count,
            ["models"] = metadata.Catalog.Models.Count(),
            ["notes"] = metadata.Environment.Notes,
            ["loaded"] = metadata.Catalog.LoadedUtc.ToLocalTime().ToString("HH:mm:ss"),
        };
    }
}
