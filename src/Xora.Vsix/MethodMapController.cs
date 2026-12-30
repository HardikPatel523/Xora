using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.Web.WebView2.Core;
using Xora.Analysis;
using Xora.Core;
using Xora.Environment;
using Xora.Metadata;
using Xora.Navigation;
using Xora.Visualization;
using Xora.XRef;
using Task = System.Threading.Tasks.Task;

namespace Xora.Vsix
{
    /// <summary>Connects commands, the Method Map engine, navigation and the WebView2 graph.</summary>
    internal sealed partial class MethodMapController : IDisposable
    {
        private readonly XoraPackage package;
        private readonly ConcurrentDictionary<string, string> moduleByNode = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim sessionGate = new SemaphoreSlim(1, 1);
        private Session session;
        private GraphHostView view;
        private CancellationTokenSource focusCts = new CancellationTokenSource();
        private CancellationTokenSource searchCts = new CancellationTokenSource();
        private bool themeHooked;
        private string currentElement;

        public MethodMapController(XoraPackage package)
        {
            this.package = package;
        }

        private static string ExtensionFolder => Path.GetDirectoryName(typeof(MethodMapController).Assembly.Location);

        private static string UserDataFolder => Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Xora", "WebView2");

        /// <summary>
        /// Shows a map for an explicit path (command argument, finder, focus): a Method Map for method paths
        /// (<c>/Classes/SalesFormLetter/Methods/run</c>), an Element Map for element paths (<c>/Tables/CustTable</c>).
        /// </summary>
        public async Task ShowMethodMapAsync(string path)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            if (!ElementPath.TryParse(path, out var parsed))
            {
                Post(Status("error", "Not a valid element or method path", "Expected a path such as /Classes/SalesFormLetter/Methods/run or /Tables/CustTable."));
                return;
            }

            if (!parsed.IsMethod)
            {
                await ShowElementMapAsync(parsed);
                return;
            }

            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = parsed.Display });

            try
            {
                var current = await GetSessionAsync(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!current.Status.Available)
                {
                    PostXRefUnavailable(current);
                    return;
                }

                var options = package.Options.ToMethodMapOptions();
                var watch = Stopwatch.StartNew();
                var graph = await Task.Run(() => current.Service.BuildAsync(parsed.Value, options, token), token);
                Remember(graph);
                if (!current.Status.SchemaVersionKnown)
                {
                    graph.Notices.Add(new Notice(NoticeLevel.Warning, $"Unrecognized cross-reference schema version {current.Status.SchemaVersion}. Results may be incomplete."));
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(GraphPayload.Create("graph", graph, source: current.Xref.Description));
                XoraLog.Info($"Method Map {parsed.Display}: {graph.Nodes.Count} nodes, {graph.Edges.Count} edges, engine {graph.ElapsedMilliseconds} ms, total {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
                // superseded by a newer request
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ReportErrorAsync("Could not build the dependencies", ex);
            }
        }

        private async Task ShowElementMapAsync(ElementPath element)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = element.ElementName });

            try
            {
                var current = await GetSessionAsync(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!current.Status.Available)
                {
                    PostXRefUnavailable(current);
                    return;
                }

                var options = package.Options.ToMethodMapOptions();
                var watch = Stopwatch.StartNew();
                var graph = await Task.Run(() => current.ElementService.BuildAsync(element.Value, options, token), token);
                Remember(graph);
                currentElement = graph.FocusId;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(GraphPayload.Create("graph", graph, source: current.Xref.Description));
                XoraLog.Info($"Element Map {element.ElementKind} {element.ElementName}: {graph.Nodes.Count} nodes, {graph.Edges.Count} edges, engine {graph.ElapsedMilliseconds} ms, total {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ReportErrorAsync("Could not build the dependencies", ex);
            }
        }

        /// <summary>
        /// Shows the Structure Map for an element path (all its methods, A–Z, with code) or a method path (its element,
        /// with that method already expanded into the methods it calls).
        /// </summary>
        public async Task ShowStructureMapAsync(string path)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            if (!ElementPath.TryParse(path, out var parsed))
            {
                Post(Status("error", "Not a valid element or method path", "Expected a path such as /Classes/SalesFormLetter or /Classes/SalesFormLetter/Methods/run."));
                return;
            }

            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = parsed.Display });

            try
            {
                var current = await GetSessionAsync(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!current.Status.Available)
                {
                    PostXRefUnavailable(current);
                    return;
                }

                var options = package.Options.ToStructureMapOptions();
                var watch = Stopwatch.StartNew();
                var map = await Task.Run(() => current.StructureService.BuildAsync(parsed.Value, options, token), token);
                Remember(map.Root);
                if (!current.Status.SchemaVersionKnown)
                {
                    map.Notices.Add(new Notice(NoticeLevel.Warning, $"Unrecognized cross-reference schema version {current.Status.SchemaVersion}. Results may be incomplete."));
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(StructurePayload.Create(map, current.Xref.Description));
                XoraLog.Info($"Structure Map {parsed.Display}: {map.Root.Children?.Count ?? 0} methods, engine {map.ElapsedMilliseconds} ms, total {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ReportErrorAsync("Could not build the flow", ex);
            }
        }

        /// <summary>
        /// Flow of a path from Impact: the first method's element with every method on the path expanded, down to the last
        /// one, so the whole chain from an affected method to the change is visible.
        /// </summary>
        public async Task ShowFlowPathAsync(IReadOnlyList<string> methodIds, IReadOnlyList<string> links)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            var ids = (methodIds ?? new string[0]).ToList();
            if (ids.Count == 0)
            {
                return;
            }

            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = ElementPath.Parse(ids[0]).Display + " → " + ElementPath.Parse(ids[ids.Count - 1]).Display });
            try
            {
                var current = await GetSessionAsync(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!current.Status.Available)
                {
                    PostXRefUnavailable(current);
                    return;
                }

                var watch = Stopwatch.StartNew();
                var map = await Task.Run(() => current.StructureService.BuildPathAsync(ids, links, package.Options.ToStructureMapOptions(), token), token);
                Remember(map.Root);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(StructurePayload.Create(map, current.Xref.Description));
                XoraLog.Info($"Flow path {ids.Count} methods ({string.Join(" > ", ids.Select(i => ElementPath.Parse(i).Display))}): {map.PathIds.Count} expanded, {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ReportErrorAsync("Could not build the flow", ex);
            }
        }

        /// <summary>Shows the Impact of the class/table/form open in the X++ editor; falls back to the finder.</summary>
        public async Task ShowElementFromEditorAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var snapshot = EditorAccess.GetActiveSnapshot();
            var context = EditorAccess.GetXppContext(snapshot);
            XoraLog.Info("Editor context (element): " + (context?.ToString() ?? "no X++ editor"));
            if (context == null || context.ElementCandidates.Count == 0)
            {
                await ShowFinderAsync(context == null ? "No X++ editor is active. Search for a class, table or other element." : "Could not determine the element in this editor. Search for it instead.");
                return;
            }

            var path = context.ElementCandidates[0];
            try
            {
                var current = await GetSessionAsync(CancellationToken.None);
                if (current.Status.Available)
                {
                    foreach (var candidate in context.ElementCandidates)
                    {
                        var names = ElementKinds.XRefNamesFor(ElementPath.Parse(candidate));
                        if ((await current.Xref.ResolveAsync(names, CancellationToken.None)).Count > 0)
                        {
                            path = candidate;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
            {
                XoraLog.Warn("Could not resolve element candidates: " + ex.Message);
            }

            await ShowImpactAsync(path);
        }

        /// <summary>
        /// "Show in Xora": Impact of the X++ method under the caret, or of the class/table/form when the caret is
        /// not inside a method; falls back to the finder without an X++ editor.
        /// </summary>
        public async Task ShowFromEditorAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var snapshot = EditorAccess.GetActiveSnapshot();
            var context = EditorAccess.GetXppContext(snapshot);
            XoraLog.Info("Editor context: " + (context?.ToString() ?? "no X++ editor (content type " + (snapshot?.ContentType ?? "none") + ")"));

            if (context == null)
            {
                await ShowFinderAsync("No X++ editor is active. Search for a class, table, form or method.");
                return;
            }

            if (context.CandidatePaths.Count == 0)
            {
                await ShowElementFromEditorAsync();
                return;
            }

            var path = context.CandidatePaths[0];
            try
            {
                var current = await GetSessionAsync(CancellationToken.None);
                if (current.Status.Available)
                {
                    var resolved = await current.Xref.ResolveAsync(context.CandidatePaths, CancellationToken.None);
                    path = context.CandidatePaths.FirstOrDefault(resolved.ContainsKey) ?? path;
                }
            }
            catch (Exception ex) when (ex is SqlException || ex is InvalidOperationException)
            {
                XoraLog.Warn("Could not resolve editor context candidates: " + ex.Message);
            }

            await ShowImpactAsync(path);
        }

        public async Task ShowFinderAsync(string message = null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            Post(new Dictionary<string, object> { ["type"] = "showFinder", ["text"] = message });
        }

        public async Task<string> RunDiagnosticsAsync(string arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var report = new StringBuilder();
            report.AppendLine("Xora " + XoraIds.Version + " diagnostics — " + DateTime.Now.ToString("s"));
            report.AppendLine("Visual Studio: " + Process.GetCurrentProcess().MainModule?.FileVersionInfo.ProductVersion);
            report.AppendLine("Extension folder: " + ExtensionFolder);
            report.AppendLine("D365 tools: " + (D365ToolsAdapter.ToolsVersion ?? "not loaded"));
            try
            {
                report.AppendLine("WebView2 runtime: " + CoreWebView2Environment.GetAvailableBrowserVersionString());
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                report.AppendLine("WebView2 runtime: unavailable (" + ex.Message + ")");
            }

            var current = await GetSessionAsync(CancellationToken.None);
            report.AppendLine("Environment: " + current.Environment);
            foreach (var note in current.Environment.Notes)
            {
                report.AppendLine("  note: " + note);
            }

            report.AppendLine("Packages: " + current.Catalog.Packages.Count + " (custom: " + string.Join(", ", current.Catalog.Packages.Where(p => !p.IsMicrosoft).Select(p => p.Name)) + ")");
            report.AppendLine($"XRef: available={current.Status.Available} schema={current.Status.SchemaVersion} known={current.Status.SchemaVersionKnown} error={current.Status.Error}");

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            AppendEditorContext(report, "Editor before");

            arguments = (arguments ?? string.Empty).Trim();
            if (arguments.StartsWith("navigate ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = arguments.Substring(9).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && ElementPath.TryParse(parts[0], out var target))
                {
                    int? line = parts.Length > 1 && int.TryParse(parts[1], out var l) ? l : (int?)null;
                    var callTarget = parts.Length > 2 ? parts[2] : null;
                    var module = current.Status.Available ? (await current.Xref.ResolveAsync(new[] { target.Value }, CancellationToken.None)).Values.FirstOrDefault()?.Module : null;
                    var watch = Stopwatch.StartNew();
                    var result = await CreateNavigator(current).NavigateAsync(target, module, line, callTarget, CancellationToken.None);
                    report.AppendLine($"Navigate {target.Display} (line {line?.ToString() ?? "-"}, call {callTarget ?? "-"}): {result} in {watch.ElapsedMilliseconds} ms");
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    AppendEditorContext(report, "Editor after");
                }
            }
#if DEBUG
            else if (arguments.StartsWith("page ", StringComparison.OrdinalIgnoreCase))
            {
                // Development-only automation hook: forwards a test action to the graph page; results are logged.
                var parts = arguments.Substring(5).Trim().Split(new[] { ' ' }, 3);
                Post(new Dictionary<string, object> { ["type"] = "test", ["action"] = parts[0], ["id"] = parts.Length > 1 ? parts[1] : null, ["arg"] = parts.Length > 2 ? parts[2] : null });
                report.AppendLine("Page action sent: " + arguments.Substring(5));
            }
            else if (arguments.StartsWith("xrefdb", StringComparison.OrdinalIgnoreCase))
            {
                // Development-only: in-memory database override (not saved) to exercise the unavailable-database state.
                package.Options.XRefDatabase = arguments.Substring(6).Trim();
                report.AppendLine("XRef database override (in memory): '" + package.Options.XRefDatabase + "'");
            }
#endif
            else if (arguments.Equals("reload", StringComparison.OrdinalIgnoreCase))
            {
                view?.Reload();
                report.AppendLine("Graph page reloaded.");
            }
            else if (arguments.StartsWith("map ", StringComparison.OrdinalIgnoreCase))
            {
                await ShowMethodMapAsync(arguments.Substring(4).Trim());
                report.AppendLine("Map requested for " + arguments.Substring(4).Trim());
            }
            else if (arguments.StartsWith("flow ", StringComparison.OrdinalIgnoreCase))
            {
                await ShowStructureMapAsync(arguments.Substring(5).Trim());
                report.AppendLine("Flow requested for " + arguments.Substring(5).Trim());
            }
            else if (arguments.StartsWith("impact ", StringComparison.OrdinalIgnoreCase))
            {
                await ShowImpactAsync(arguments.Substring(7).Trim());
                report.AppendLine("Impact requested for " + arguments.Substring(7).Trim());
            }

            var text = report.ToString();
            XoraLog.Info(text);
            try
            {
                Directory.CreateDirectory(XoraLog.LogFolder);
                File.WriteAllText(Path.Combine(XoraLog.LogFolder, "diagnostics.txt"), text);
            }
            catch (IOException)
            {
            }

            return text;
        }

        public void Dispose()
        {
            focusCts.Cancel();
            searchCts.Cancel();
            perfCts.Cancel();
            traceCts.Cancel();
            CloseTrace();
            if (themeHooked)
            {
                VSColorTheme.ThemeChanged -= OnThemeChanged;
            }
        }

        private static void AppendEditorContext(StringBuilder report, string title)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var snapshot = EditorAccess.GetActiveSnapshot();
            var context = EditorAccess.GetXppContext(snapshot);
            report.AppendLine(title + ": " + (context?.ToString() ?? "content type " + (snapshot?.ContentType ?? "none") + ", doc " + snapshot?.DocumentPath));
            if (snapshot != null && snapshot.CaretLine < snapshot.Lines.Count)
            {
                var text = snapshot.Lines[snapshot.CaretLine].Trim();
                report.AppendLine($"  caret line {snapshot.CaretLine + 1}/{snapshot.Lines.Count}: {(text.Length > 160 ? text.Substring(0, 160) : text)}");
            }
        }

        private async Task EnsureViewAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var window = await package.ShowToolWindowAsync(typeof(MethodMapToolWindow), 0, true, package.DisposalToken) as MethodMapToolWindow;
            if (window == null)
            {
                throw new InvalidOperationException("Cannot create the Xora window.");
            }

            if (view == null)
            {
                view = window.View;
                view.MessageReceived += (s, m) => OnMessage(m);
                view.Diagnostic += (s, text) => XoraLog.Warn(text);
                var webRoot = Path.Combine(ExtensionFolder, "web");
#if DEBUG
                const bool devTools = true;
#else
                const bool devTools = false;
#endif
                await view.InitializeAsync(webRoot, UserDataFolder, devTools);
                if (!themeHooked)
                {
                    VSColorTheme.ThemeChanged += OnThemeChanged;
                    themeHooked = true;
                }

                PostTheme();
            }
        }

        private void OnThemeChanged(ThemeChangedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            PostTheme();
        }

        private void PostTheme()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var background = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            var foreground = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowTextColorKey);
            var accent = VSColorTheme.GetThemedColor(EnvironmentColors.SystemHighlightColorKey);
            var dark = (background.R * 299 + background.G * 587 + background.B * 114) / 1000 < 128;
            view?.SetBackground(System.Windows.Media.Color.FromRgb(background.R, background.G, background.B));
            Post(new Dictionary<string, object>
            {
                ["type"] = "theme",
                ["dark"] = dark,
                ["background"] = Hex(background),
                ["foreground"] = Hex(foreground),
                ["accent"] = Hex(accent),
            });
        }

        private static string Hex(System.Drawing.Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

        private void Post(object payload)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            view?.Post(payload);
        }

        private void OnMessage(BridgeMessage message)
        {
            switch (message.Type)
            {
                case "ready":
                    PostTheme();
                    break;
                case "focus":
                    // Impact replaced the Dependencies view: a focus without a view opens Impact.
                    _ = package.JoinableTaskFactory.RunAsync(() => message.View == BridgeProtocol.StructureView
                        ? ShowStructureMapAsync(message.Id)
                        : ShowImpactAsync(message.Id));
                    break;
                case "expand":
                    _ = package.JoinableTaskFactory.RunAsync(() => ExpandAsync(message));
                    break;
                case "calls":
                    _ = package.JoinableTaskFactory.RunAsync(() => LoadStructureCallsAsync(message));
                    break;
                case "relations":
                    _ = package.JoinableTaskFactory.RunAsync(() => ShowRelationsAsync(message.Ids));
                    break;
                case "relationDetail":
                    _ = package.JoinableTaskFactory.RunAsync(() => LoadRelationDetailAsync(message));
                    break;
                case "history":
                    _ = package.JoinableTaskFactory.RunAsync(() => ShowHistoryAsync(message.Id, message.Part));
                    break;
                case "historyDiff":
                case "commitDetail":
                case "openCommit":
                    _ = package.JoinableTaskFactory.RunAsync(() => HistoryRequestAsync(message));
                    break;
                case "impact":
                    _ = package.JoinableTaskFactory.RunAsync(() => ShowImpactAsync(message.Id));
                    break;
                case "flowPath":
                    _ = package.JoinableTaskFactory.RunAsync(() => ShowFlowPathAsync(message.Ids, message.Links));
                    break;
                case "open":
                    _ = package.JoinableTaskFactory.RunAsync(() => OpenAsync(message));
                    break;
                case "search":
                    _ = package.JoinableTaskFactory.RunAsync(() => SearchAsync(message));
                    break;
                case "log":
                    XoraLog.Info("page: " + message.Text);
                    break;
                case "perfInit":
                case "perfScan":
                case "perfCancel":
                case "traceImport":
                case "traceCancel":
                    OnPerformanceMessage(message);
                    break;
                case "traceChildren":
                case "traceDetail":
                case "traceCode":
                case "traceSearch":
                case "traceLocate":
                case "traceFilter":
                case "traceReveal":
                case "traceRevealAll":
                case "traceOpenSource":
                case "traceClose":
                    OnTraceExplorerMessage(message);
                    break;
                case "modelInit":
                case "modelGraph":
                case "modelRefresh":
                case "openDescriptor":
                    OnModelMessage(message);
                    break;
            }
        }

        private async Task ExpandAsync(BridgeMessage message)
        {
            var dir = message.Direction == Direction.Upstream ? "up" : "down";
            try
            {
                var current = await GetSessionAsync(package.DisposalToken);
                var watch = Stopwatch.StartNew();
                var options = package.Options.ToMethodMapOptions();
                var element = currentElement;
                var fragment = ElementMapService.IsCategoryId(message.Id)
                    ? await Task.Run(() => current.ElementService.PageAsync(element, message.Id, message.Offset, options, package.DisposalToken))
                    : await Task.Run(() => current.Service.ExpandAsync(message.Id, message.Direction.Value, message.Offset, options, package.DisposalToken));
                Remember(fragment);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var payload = GraphPayload.Create("fragment", fragment, message.Id, dir, current.Xref.Description);
                payload["offset"] = message.Offset;
                Post(payload);
                XoraLog.Info($"Expand {message.Id} {dir} @{message.Offset}: {fragment.Nodes.Count} nodes in {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "fragment", ["anchor"] = message.Id, ["dir"] = dir, ["nodes"] = new object[0], ["edges"] = new object[0], ["error"] = Describe(ex) });
                XoraLog.Error("Expand failed for " + message.Id, ex);
            }
        }

        /// <summary>
        /// History view: commits (local Git) that changed the element of <paramref name="path"/>, per part. A method path
        /// preselects that method; <paramref name="parts"/> may name candidate part keys (first one that exists wins).
        /// </summary>
        public async Task ShowHistoryAsync(string path, params string[] parts)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            if (!ElementPath.TryParse(path, out var parsed))
            {
                Post(Status("error", "Not a valid element or method path", "Expected a path such as /Tables/CustTable or /Classes/SalesFormLetter/Methods/run."));
                return;
            }

            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = parsed.ElementName + " · history" });
            try
            {
                var current = await GetSessionAsync(token); // history needs only the metadata folders and Git, not the database
                var watch = Stopwatch.StartNew();
                var history = await Task.Run(() => current.HistoryService.GetHistoryAsync(parsed.Value, HistoryService.DefaultMaxCommits, token), token);
                var candidates = (parts ?? new string[0]).Where(p => !string.IsNullOrEmpty(p)).Concat(parsed.IsMethod ? new[] { parsed.Value } : new string[0]);
                var selected = candidates.FirstOrDefault(c => history.Parts.Any(p => string.Equals(p.Key, c, StringComparison.OrdinalIgnoreCase)));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(new Dictionary<string, object>
                {
                    ["type"] = "history",
                    ["element"] = history.ElementId,
                    ["title"] = history.Title,
                    ["kind"] = history.Kind,
                    ["file"] = history.File,
                    ["repository"] = history.Repository,
                    ["versioned"] = history.IsVersioned,
                    ["truncated"] = history.Truncated,
                    ["part"] = selected,
                    ["elapsedMs"] = history.ElapsedMilliseconds,
                    ["notices"] = history.Notices.Select(n => new Dictionary<string, object> { ["level"] = n.Level.ToString().ToLowerInvariant(), ["text"] = n.Text }).ToList(),
                    ["parts"] = history.Parts.Select(p => new Dictionary<string, object>
                    {
                        ["key"] = p.Key, ["category"] = p.Category, ["name"] = p.Name, ["code"] = p.IsCode, ["exists"] = p.Exists, ["changes"] = p.Changes,
                    }).ToList(),
                    ["commits"] = history.Commits.Select(c => new Dictionary<string, object>
                    {
                        ["hash"] = c.Hash,
                        ["author"] = c.Author,
                        ["email"] = c.Email,
                        ["date"] = c.Date.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                        ["subject"] = c.Subject,
                        ["changes"] = c.Changes.Select(x => new Dictionary<string, object> { ["key"] = x.Key, ["kind"] = x.Kind }).ToList(),
                    }).ToList(),
                });
                XoraLog.Info($"History {parsed.Display}: {history.Commits.Count} commits, {history.Parts.Count} parts, versioned={history.IsVersioned}, {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ReportErrorAsync("Could not load the history", ex);
            }
        }

        /// <summary>History: Show History for the method under the caret (or the element) in the X++ editor.</summary>
        public async Task ShowHistoryFromEditorAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var context = EditorAccess.GetXppContext(EditorAccess.GetActiveSnapshot());
            XoraLog.Info("Editor context (history): " + (context?.ToString() ?? "no X++ editor"));
            if (context == null || (context.CandidatePaths.Count == 0 && context.ElementCandidates.Count == 0))
            {
                await ShowFinderAsync("No X++ editor is active. Search for a class, table or form, then open its History tab.");
                return;
            }

            var element = context.CandidatePaths.Count > 0 ? ElementPath.Parse(context.CandidatePaths[0]).ElementRootPath : context.ElementCandidates[0];
            await ShowHistoryAsync(element, context.CandidatePaths.ToArray());
        }

        private async Task HistoryRequestAsync(BridgeMessage message)
        {
            Dictionary<string, object> reply;
            try
            {
                var current = await GetSessionAsync(package.DisposalToken);
                var history = current.HistoryService;
                switch (message.Type)
                {
                    case "historyDiff":
                        var diff = await Task.Run(() => history.GetDiffAsync(message.Id, message.Part, message.Hash, HistoryService.DefaultMaxCommits, package.DisposalToken));
                        reply = new Dictionary<string, object>
                        {
                            ["type"] = "historyDiff",
                            ["part"] = diff.Key,
                            ["hash"] = diff.Hash,
                            ["name"] = diff.Name,
                            ["code"] = diff.IsCode,
                            ["kind"] = diff.Kind,
                            ["rows"] = diff.Rows.Select(r => new Dictionary<string, object> { ["t"] = r.Type, ["l"] = r.Left, ["r"] = r.Right, ["ln"] = r.LeftNo, ["rn"] = r.RightNo, ["n"] = r.Count }).ToList(),
                        };
                        break;

                    case "commitDetail":
                        if (message.Hash == HistoryService.WorkingCopy)
                        {
                            reply = new Dictionary<string, object> { ["type"] = "commitDetail", ["hash"] = message.Hash, ["message"] = "Changes in the working copy that are not committed yet.", ["files"] = new object[0], ["url"] = false };
                            break;
                        }

                        var commit = await Task.Run(() => history.GetCommitAsync(message.Id, message.Hash, package.DisposalToken));
                        var url = await Task.Run(() => history.GetCommitUrlAsync(message.Id, message.Hash, package.DisposalToken));
                        reply = new Dictionary<string, object>
                        {
                            ["type"] = "commitDetail",
                            ["hash"] = commit?.Hash ?? message.Hash,
                            ["author"] = commit?.Author,
                            ["email"] = commit?.Email,
                            ["date"] = commit?.Date.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                            ["message"] = commit?.Message,
                            ["parents"] = commit?.Parents ?? new string[0],
                            ["files"] = (commit?.Files ?? new CommitFile[0]).Select(f => new Dictionary<string, object> { ["status"] = f.Status, ["path"] = f.Path }).ToList(),
                            ["url"] = url != null,
                        };
                        break;

                    default: // openCommit: the browser opens the commit page built from the repository's own remote (https only)
                        var link = await Task.Run(() => history.GetCommitUrlAsync(message.Id, message.Hash, package.DisposalToken));
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                        if (link == null)
                        {
                            Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "warning", ["text"] = "No web address is known for this repository." });
                            return;
                        }

                        Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
                        XoraLog.Info("Opened commit page " + link);
                        Post(new Dictionary<string, object> { ["type"] = "toast", ["level"] = "info", ["text"] = "Opening the commit in your browser…" });
                        return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Error("History request failed: " + message.Type, ex);
                reply = new Dictionary<string, object> { ["type"] = message.Type, ["part"] = message.Part, ["hash"] = message.Hash, ["error"] = Describe(ex) };
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(reply);
        }

        /// <summary>
        /// Impact (a mode of Dependencies): everything that can be affected by a change to the method, field, enum value or
        /// element, up to the entry points a tester can run. The page also gets the element's methods, fields and enum values
        /// so another part can be picked.
        /// </summary>
        public async Task ShowImpactAsync(string path)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            var target = ImpactPaths.Normalize(path);
            if (target == null)
            {
                Post(Status("error", "Not a valid impact target", "Expected a method, field, enum value or element path, such as /Tables/CustTable/Fields/AccountNum."));
                return;
            }

            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            var element = ElementPath.Parse(target).ElementRootPath;
            var (label, owner) = ImpactPaths.Describe(target);
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = (ImpactPaths.KindOf(target) == ImpactPaths.ElementKind ? label : owner + "." + label) + " · impact" });
            try
            {
                var current = await GetSessionAsync(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!current.Status.Available)
                {
                    PostXRefUnavailable(current);
                    return;
                }

                var options = new ImpactOptions { ExcludeTestModels = package.Options.ToMethodMapOptions().ExcludeTestModels };
                var watch = Stopwatch.StartNew();
                var result = await Task.Run(() => current.ImpactService.AnalyzeAsync(target, options, token), token);
                var targets = await Task.Run(() => ReadImpactTargets(current, element), token);
                foreach (var item in result.Items.Where(i => i.Module != null))
                {
                    moduleByNode[item.Id] = item.Module;
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(ImpactPayload.Create(result, element, targets, current.Xref.Description));
                XoraLog.Info($"Impact {target}: {result.Items.Count} items, {result.Items.Count(i => i.EntryKind != null)} entry points, depth {result.DepthReached}, " +
                             $"truncated={result.Truncated}, engine {result.ElapsedMilliseconds} ms, total {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                XoraLog.Error("Impact failed for " + target, ex);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(ImpactPayload.Error(target, "Could not analyse the impact: " + Describe(ex)));
            }
        }

        /// <summary>Methods, fields and enum values of the element (from its source file), for the Impact target picker.</summary>
        private static IReadOnlyList<ImpactTargetOption> ReadImpactTargets(Session current, string elementId)
        {
            try
            {
                var element = ElementPath.Parse(elementId);
                var file = current.Locator.Find(element, null);
                if (file == null || !File.Exists(file))
                {
                    return new ImpactTargetOption[0];
                }

                // Every part with an identity of its own: methods, fields, field groups, indexes, relations, data sources,
                // controls, enum values, … (the declaration, properties and design count as the element itself).
                var parts = ElementPartReader.Read(File.ReadAllText(file), elementId).Values.OrderBy(p => p.Order);
                var options = new List<ImpactTargetOption>();
                foreach (var part in parts)
                {
                    string id = null;
                    if (part.Category == "Methods")
                    {
                        id = ElementPath.TryParse(part.Key, out var method) && method.IsMethod ? method.Value : null;
                    }
                    else if (part.Category != "Declaration" && part.Category != "Properties" && part.Category != "Design")
                    {
                        id = element.Value + "/" + part.Category + "/" + part.Name;
                    }

                    if (id != null && ElementPath.IsValid(id) && ImpactPaths.KindOf(id) != ImpactPaths.ElementKind)
                    {
                        options.Add(new ImpactTargetOption { Id = id, Category = part.Category, Name = part.Name });
                    }
                }

                return options;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException)
            {
                XoraLog.Warn("Could not read the parts of " + elementId + ": " + ex.Message);
                return new ImpactTargetOption[0];
            }
        }

        /// <summary>Relations view: how the given components (element or method paths) relate, directly or through one element.</summary>
        public async Task ShowRelationsAsync(IReadOnlyList<string> paths)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            await EnsureViewAsync();
            var valid = (paths ?? new string[0]).Where(ElementPath.IsValid).ToList();
            if (valid.Count == 0)
            {
                Post(Status("error", "No components", "Add classes, tables, forms or other elements to see how they relate."));
                return;
            }

            focusCts.Cancel();
            focusCts = new CancellationTokenSource();
            var token = focusCts.Token;
            Post(new Dictionary<string, object> { ["type"] = "loading", ["text"] = "Relations · " + valid.Count + " components" });
            try
            {
                var current = await GetSessionAsync(token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!current.Status.Available)
                {
                    PostXRefUnavailable(current);
                    return;
                }

                var options = package.Options.ToMethodMapOptions();
                var watch = Stopwatch.StartNew();
                var graph = await Task.Run(() => current.RelationsService.BuildAsync(valid, options, token), token);
                Remember(graph);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(GraphPayload.Create("graph", graph, source: current.Xref.Description));
                XoraLog.Info($"Relations {string.Join(", ", valid.Select(p => ElementPath.Parse(p).ElementName))}: {graph.Nodes.Count} nodes, {graph.Edges.Count} edges, engine {graph.ElapsedMilliseconds} ms, total {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ReportErrorAsync("Could not build the relations", ex);
            }
        }

        private async Task LoadRelationDetailAsync(BridgeMessage message)
        {
            List<Dictionary<string, object>> items = null;
            string error = null;
            try
            {
                var current = await GetSessionAsync(package.DisposalToken);
                var references = await Task.Run(() => current.RelationsService.GetReferencesAsync(message.Id, message.TargetId, 200, package.DisposalToken));
                items = references.Select(r => new Dictionary<string, object>
                {
                    ["source"] = r.SourcePath,
                    ["target"] = r.TargetPath,
                    ["kind"] = ReferenceKindName(r.Kind),
                    ["line"] = r.Line,
                    ["refs"] = r.References,
                }).ToList();
                XoraLog.Info($"Relation detail {message.Id} -> {message.TargetId}: {items.Count} references");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                error = Describe(ex);
                XoraLog.Error("Relation detail failed", ex);
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(new Dictionary<string, object>
            {
                ["type"] = "relationDetail",
                ["requestId"] = message.RequestId,
                ["from"] = message.Id,
                ["to"] = message.TargetId,
                ["items"] = (object)items ?? new object[0],
                ["error"] = error,
            });
        }

        private static string ReferenceKindName(ReferenceKind kind)
        {
            switch (kind)
            {
                case ReferenceKind.MethodCall: return "call";
                case ReferenceKind.TypeReference: return "type";
                case ReferenceKind.InterfaceImplementation: return "implements";
                case ReferenceKind.ClassExtended: return "extends";
                case ReferenceKind.Attribute: return "attribute";
                case ReferenceKind.MethodOverride: return "override";
                case ReferenceKind.Property: return "property";
                case ReferenceKind.TestCall:
                case ReferenceKind.TestHelperCall: return "test call";
                case ReferenceKind.Tag: return "tag";
                default: return "reference";
            }
        }

        private async Task LoadStructureCallsAsync(BridgeMessage message)
        {
            try
            {
                var current = await GetSessionAsync(package.DisposalToken);
                var watch = Stopwatch.StartNew();
                var options = package.Options.ToStructureMapOptions();
                var node = await Task.Run(() => current.StructureService.ExpandAsync(message.Id, options, package.DisposalToken));
                Remember(node);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(StructurePayload.Calls(message.Instance, node));
                XoraLog.Info($"Structure calls {message.Id}: {node.Children?.Count ?? 0} of {node.ChildrenTotal} in {watch.ElapsedMilliseconds} ms");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(StructurePayload.Calls(message.Instance, null, Describe(ex)));
                XoraLog.Error("Structure calls failed for " + message.Id, ex);
            }
        }

        private async Task OpenAsync(BridgeMessage message)
        {
            try
            {
                // Navigation needs only the metadata folders, not the cross-reference database.
                var metadata = await GetMetadataAsync(false, package.DisposalToken);
                var path = ElementPath.Parse(message.Id);
                if (ElementMapService.IsCategoryId(path.Value))
                {
                    return;
                }

                var module = message.Module ?? (moduleByNode.TryGetValue(path.Value, out var m) ? m : null);
                var navigator = new XppNavigator(package, (p, mod) => metadata.Locator.Find(p, mod));
                var result = path.IsMethod
                    ? await navigator.NavigateAsync(path, module, message.Line, message.CallTarget, package.DisposalToken, message.LineOffset)
                    : await navigator.OpenElementAsync(path, module, package.DisposalToken);
                XoraLog.Info($"Navigate {path.Display}: {result}");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object>
                {
                    ["type"] = "toast",
                    ["level"] = result.Success ? (result.Line >= 0 ? "info" : "warning") : "error",
                    ["text"] = result.Success ? (result.Line >= 0 ? "Opened " + result.Message : result.Message) : result.Message,
                });
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is OperationCanceledException))
            {
                await ReportErrorAsync("Navigation failed", ex, toast: true);
            }
        }

        private async Task SearchAsync(BridgeMessage message)
        {
            searchCts.Cancel();
            searchCts = new CancellationTokenSource();
            var token = searchCts.Token;
            try
            {
                var current = await GetSessionAsync(token);
                var items = new List<Dictionary<string, object>>();
                string error = null;
                if (current.Status.Available)
                {
                    var watch = Stopwatch.StartNew();
                    var query = message.Query.Trim();

                    // A plain name lists matching elements first, then methods.
                    if (query.IndexOf('.') < 0 && query.IndexOf(':') < 0)
                    {
                        var elements = await Task.Run(() => current.Xref.SearchElementsAsync(query, 12, token), token);
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var result in elements
                            .Select(r => (r, id: ElementKinds.ToElementId(r.Path)))
                            .Where(x => x.id != null)
                            .OrderBy(x => string.Equals(ElementPath.Parse(x.id).ElementName, query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                            .ThenBy(x => x.id.Length))
                        {
                            if (seen.Add(result.id) && seen.Count <= 15)
                            {
                                var element = ElementPath.Parse(result.id);
                                items.Add(new Dictionary<string, object>
                                {
                                    ["id"] = element.Value,
                                    ["type"] = "element",
                                    ["label"] = element.ElementName,
                                    ["owner"] = element.ElementKindDisplay,
                                    ["kind"] = "Element",
                                    ["module"] = result.r.Module,
                                    ["custom"] = current.Catalog.IsCustom(result.r.Module),
                                });
                            }
                        }
                    }

                    var results = await Task.Run(() => current.Xref.SearchMethodsAsync(query, 40 - Math.Min(items.Count, 15), token), token);
                    foreach (var result in results)
                    {
                        if (ElementPath.TryParse(result.Path, out var path))
                        {
                            items.Add(new Dictionary<string, object>
                            {
                                ["id"] = path.Value,
                                ["type"] = "method",
                                ["label"] = path.MethodName,
                                ["owner"] = path.OwnerDisplay,
                                ["kind"] = path.ElementKind,
                                ["module"] = result.Module,
                                ["custom"] = current.Catalog.IsCustom(result.Module),
                            });
                        }
                    }

                    XoraLog.Info($"Search '{message.Query}': {items.Count} results in {watch.ElapsedMilliseconds} ms");
                }
                else
                {
                    error = "Cross-reference database unavailable: " + current.Status.Error;
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                Post(new Dictionary<string, object> { ["type"] = "searchResult", ["requestId"] = message.RequestId, ["items"] = items, ["error"] = error });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                Post(new Dictionary<string, object> { ["type"] = "searchResult", ["requestId"] = message.RequestId, ["items"] = new object[0], ["error"] = Describe(ex) });
            }
        }

        private XppNavigator CreateNavigator(Session current) => new XppNavigator(package, (path, module) => current.Locator.Find(path, module));

        private void Remember(AnalysisGraph graph)
        {
            foreach (var node in graph.Nodes.Where(n => n.Module != null))
            {
                moduleByNode[node.Id] = node.Module;
            }
        }

        private void Remember(StructureNode node)
        {
            if (node == null)
            {
                return;
            }

            if (node.Module != null)
            {
                moduleByNode[node.Id] = node.Module;
            }

            foreach (var child in node.Children ?? Enumerable.Empty<StructureNode>())
            {
                Remember(child);
            }
        }

        private async Task<Session> GetSessionAsync(CancellationToken cancellationToken)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var options = package.Options;
            var signature = options.EnvironmentSignature;
            var overrides = options.ToOverrides();
            var timeout = Math.Max(5, Math.Min(600, options.QueryTimeoutSeconds));

            await sessionGate.WaitAsync(cancellationToken);
            try
            {
                if (session != null && session.Signature == signature && session.Status.Available)
                {
                    return session;
                }

                session = await Task.Run(async () =>
                {
                    var watch = Stopwatch.StartNew();
                    var environment = EnvironmentDetector.Detect(overrides);
                    var catalog = ModelCatalog.Load(environment.MetadataRoots);
                    var locator = new ElementFileLocator(catalog);
                    var sources = new MetadataSourceProvider(locator); // shared: Dependencies and Flow use one parsed-file cache
                    var xref = new SqlXRefSource(environment.XRefServer ?? string.Empty, environment.XRefDatabase ?? string.Empty, timeout);
                    var status = environment.HasXRef
                        ? await xref.GetStatusAsync(cancellationToken)
                        : new XRefStatus { Available = false, Error = "No cross-reference database is configured for the active D365 development configuration." };
                    XoraLog.Info($"Session: {environment}; packages={catalog.Packages.Count}; xref available={status.Available} schema={status.SchemaVersion}; {watch.ElapsedMilliseconds} ms");
                    var elementService = new ElementMapService(xref, catalog);
                    return new Session
                    {
                        Signature = signature,
                        Environment = environment,
                        Catalog = catalog,
                        Locator = locator,
                        Xref = xref,
                        Status = status,
                        Service = new MethodMapService(xref, catalog, new MetadataMethodProvider(locator), sources),
                        ElementService = elementService,
                        StructureService = new StructureMapService(xref, catalog, sources),
                        RelationsService = new RelationsService(elementService, xref, catalog),
                        ImpactService = new ImpactService(xref, catalog),
                        HistoryService = new HistoryService(new GitVersionControl(), p => locator.Find(p, null), ElementPartReader.Read),
                    };
                }, cancellationToken);
                return session;
            }
            finally
            {
                sessionGate.Release();
            }
        }

        private void PostXRefUnavailable(Session current)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var detail = $"Server: {current.Environment.XRefServer ?? "(none)"} · Database: {current.Environment.XRefDatabase ?? "(none)"}\n{current.Status.Error}\n\n" +
                         "Xora reads the cross-reference database of your D365 development configuration (read-only). " +
                         "Check that SQL Server / LocalDB is running, or set an override in Tools › Options › Xora.";
            Post(Status("error", "Cross-reference database unavailable", detail));
            XoraLog.Warn("XRef unavailable: " + current.Status.Error);
        }

        private async Task ReportErrorAsync(string title, Exception ex, bool toast = false)
        {
            XoraLog.Error(title, ex);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Post(toast
                ? new Dictionary<string, object> { ["type"] = "toast", ["level"] = "error", ["text"] = title + ": " + Describe(ex) }
                : Status("error", title, Describe(ex)));
        }

        private static string Describe(Exception ex) =>
            ex is SqlException sql ? "Cross-reference query failed (" + sql.Number + "): " + sql.Message : ex.Message;

        private static Dictionary<string, object> Status(string level, string title, string text) =>
            new Dictionary<string, object> { ["type"] = "status", ["level"] = level, ["title"] = title, ["text"] = text };

        private sealed class Session
        {
            public string Signature { get; set; }

            public DevelopmentEnvironment Environment { get; set; }

            public ModelCatalog Catalog { get; set; }

            public ElementFileLocator Locator { get; set; }

            public SqlXRefSource Xref { get; set; }

            public XRefStatus Status { get; set; }

            public MethodMapService Service { get; set; }

            public ElementMapService ElementService { get; set; }

            public RelationsService RelationsService { get; set; }

            public HistoryService HistoryService { get; set; }

            public ImpactService ImpactService { get; set; }

            public StructureMapService StructureService { get; set; }
        }
    }
}

