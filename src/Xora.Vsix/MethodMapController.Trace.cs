using System;
using System.Collections.Generic;

using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Xora.Analysis.Performance;
using Xora.Analysis.Trace;
using Xora.Metadata;
using Xora.Visualization;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>
    /// Trace Explorer: imports a D365 F&amp;O trace (.etl) into a local, encrypted index and answers the page's tree,
    /// detail, search and reveal requests. Nothing leaves the machine; the index is deleted when the trace is closed,
    /// replaced or Visual Studio exits (leftovers from a crash are deleted at the next import).
    /// </summary>
    internal sealed partial class MethodMapController
    {
        private readonly ReaderWriterLockSlim explorerLock = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);
        private TraceExplorer explorer;
        private CancellationTokenSource traceSearchCts = new CancellationTokenSource();

        private static string TraceRoot => TraceIndex.RootFolder(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData));

        /// <summary>
        /// Extensions › Xora › Trace Explorer: Performance Lens › Trace with the execution tree. Command Window:
        /// <c>Xora.TraceExplorer [path]</c> imports that .etl (or Xora trace CSV) directly.
        /// </summary>
        public async Task ShowTraceExplorerAsync(string arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            Post(new Dictionary<string, object> { ["type"] = "perfOpen", ["preset"] = "trace" });
            await PerfInitAsync();
            var path = (arguments ?? string.Empty).Trim().Trim('"');
            if (path.Length > 0)
            {
                if (!File.Exists(path))
                {
                    Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "error", ["text"] = "Trace not found: " + path });
                    return;
                }

                await TraceImportAsync(false, path);
                return;
            }

            if (explorer != null)
            {
                Post(TracePayload.Index(explorer, lastScan == null ? 0 : lastScan.Findings.Count(f => f.Observed != null)));
            }
        }

        private void OnTraceExplorerMessage(BridgeMessage message)
        {
            switch (message.Type)
            {
                case "traceFilter":
                    // Applied synchronously so that the page's next requests already see it.
                    var filter = new TraceFilter { ShowSql = message.ShowSql, MinDuration = (long)(message.MinMilliseconds * 10_000) };
                    filter.Users.UnionWith(message.Users);
                    filter.Sessions.UnionWith(message.Sessions);
                    filter.Models.UnionWith(message.Models);
                    WithExplorer(e => e.SetFilter(filter));
                    break;
                case "traceRevealAll":
                    WithExplorer(e => e.Masker.RevealAll = message.On && e.Masker.Mode != TraceMaskingMode.Off);
                    XoraLog.Info("Trace Explorer: reveal all values " + (message.On ? "on" : "off"));
                    if (explorer != null)
                    {
                        Post(TracePayload.Index(explorer, 0));
                    }

                    break;
                case "traceClose":
                    CloseTrace();
                    Post(new Dictionary<string, object> { ["type"] = "traceClosed" });
                    break;
                case "traceSearch":
                    traceSearchCts.Cancel();
                    traceSearchCts = new CancellationTokenSource();
                    var searchToken = traceSearchCts.Token;
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceQueryAsync(message, e => TracePayload.Search(e.Search(message.Query, 1000, searchToken), e, message.RequestId), searchToken));
                    break;
                case "traceChildren":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceQueryAsync(message, e =>
                        TracePayload.Children(e.Children(message.TraceNode, message.TraceGroup, message.Offset, message.Limit, package.DisposalToken), message.RequestId), package.DisposalToken));
                    break;
                case "traceDetail":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceQueryAsync(message, e =>
                    {
                        var detail = e.Detail(message.TraceNode);
                        return detail == null ? null : TracePayload.Detail(detail, e, message.RequestId);
                    }, package.DisposalToken));
                    break;
                case "traceCode":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceQueryAsync(message, e => TracePayload.Code(e.Code(message.TraceNode), message.RequestId), package.DisposalToken));
                    break;
                case "traceLocate":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceQueryAsync(message, e => TracePayload.Locate(message.TraceNode, e.Locate(message.TraceNode, package.DisposalToken)), package.DisposalToken));
                    break;
                case "traceReveal":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceQueryAsync(message, e =>
                    {
                        if (e.Masker.Mode == TraceMaskingMode.Off)
                        {
                            return null;
                        }

                        var text = message.TraceUser >= 0 ? e.RevealUser(message.TraceUser) : e.Reveal(message.TraceNode, message.Slot);
                        return new Dictionary<string, object>
                        {
                            ["type"] = "traceRevealed",
                            ["user"] = message.TraceUser,
                            ["node"] = message.TraceNode,
                            ["slot"] = message.Slot,
                            ["text"] = text,
                        };
                    }, package.DisposalToken));
                    break;
                case "traceOpenSource":
                    _ = package.JoinableTaskFactory.RunAsync(() => TraceOpenSourceAsync(message.TraceNode));
                    break;
            }
        }

        private void WithExplorer(Action<TraceExplorer> action)
        {
            explorerLock.EnterReadLock();
            try
            {
                if (explorer != null)
                {
                    action(explorer);
                }
            }
            finally
            {
                explorerLock.ExitReadLock();
            }
        }

        /// <summary>Runs a read query off the UI thread; the index cannot be closed while it runs.</summary>
        private async Task TraceQueryAsync(BridgeMessage message, Func<TraceExplorer, Dictionary<string, object>> query, CancellationToken token)
        {
            try
            {
                var payload = await Task.Run(() =>
                {
                    explorerLock.EnterReadLock();
                    try
                    {
                        return explorer == null ? null : query(explorer);
                    }
                    finally
                    {
                        explorerLock.ExitReadLock();
                    }
                }, token);
                if (payload != null)
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Post(payload);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Error("Trace Explorer " + message.Type + " failed", ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "error", ["text"] = "Trace Explorer: " + ex.Message });
            }
        }

        private async Task TraceOpenSourceAsync(int node)
        {
            string path = null;
            await Task.Run(() => WithExplorer(e => path = e.Detail(node)?.MethodPath));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (path == null)
            {
                Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "warning", ["text"] = "This method is not in the local metadata (kernel or system method, or a model that is not installed here)." });
                return;
            }

            await OpenAsync(new BridgeMessage { Type = "open", Id = path });
        }

        /// <summary>Imports an .etl trace: decode with the local AOS manifests, index, then publish hotspots and the tree.</summary>
        private async Task<TraceImportResult> ImportEtlAsync(string file, MetadataSession metadata, IProgress<double> progress, CancellationToken token)
        {
            var folder = EtwManifest.FindDefaultFolder(package.Options.TraceManifestFolder);
            if (folder == null || !Directory.Exists(folder))
            {
                throw new TraceFormatException("Decoding an .etl trace needs the instrumentation manifests of the AOS (…\\AOSService\\webroot\\bin\\Monitoring), " +
                                               "which were not found on this machine. Set their folder in Tools › Options › Xora › Trace Explorer.");
            }

            var manifest = await Task.Run(() => EtwManifest.Load(folder, EtwManifest.XoraProviders), token);
            var problem = EtlTraceIndexer.CheckManifest(manifest);
            if (problem != null)
            {
                throw new TraceFormatException(problem + " Folder: " + folder);
            }

            CloseTrace();
            var deleted = await Task.Run(() => TraceIndex.DeleteStale(TraceRoot, null), token);
            if (deleted > 0)
            {
                XoraLog.Info($"Trace Explorer: deleted {deleted} index folder(s) left from an earlier session");
            }

            var index = await Task.Run(() => new EtlTraceIndexer(manifest).Build(file, TraceRoot, progress, token), token);
            var repository = new AxMetadataRepository(metadata.Catalog);
            var lookup = new MetadataTraceSourceLookup(repository);
            var resolver = new TraceNameResolver(repository);
            var created = new TraceExplorer(index, lookup, new TraceMasker(package.Options.TraceMasking));
            var result = await Task.Run(() => created.ToImportResult((name, sourcePath) =>
            {
                var source = lookup.Find(name, sourcePath);
                if (source != null)
                {
                    return new TraceResolution { Status = "resolved", MethodId = source.Path };
                }

                return sourcePath == null ? resolver.Resolve(name) : new TraceResolution { Reason = "Not found in the local metadata (kernel or system method, or a model that is not installed here)." };
            }), token);

            explorerLock.EnterWriteLock();
            try
            {
                explorer = created;
            }
            finally
            {
                explorerLock.ExitWriteLock();
            }

            XoraLog.Info($"Trace Explorer: {Path.GetFileName(file)} {index.SourceBytes / (1024 * 1024)} MB, {index.Events:N0} events, {index.MethodCalls:N0} calls, {index.SqlStatements:N0} statements, " +
                         $"{index.BindCount:N0} binds, {index.Sessions.Count} sessions, {index.Undecoded:N0} undecoded, {index.ElapsedMilliseconds} ms (manifests: {manifest.Files.Count} in {folder})");
            return result;
        }

        private void CloseTrace()
        {
            traceSearchCts.Cancel();
            TraceExplorer closing;
            explorerLock.EnterWriteLock();
            try
            {
                closing = explorer;
                explorer = null;
            }
            finally
            {
                explorerLock.ExitWriteLock();
            }

            closing?.Dispose();
        }
    }
}
