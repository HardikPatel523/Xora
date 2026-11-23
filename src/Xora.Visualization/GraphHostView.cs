using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Xora.Visualization
{
    /// <summary>
    /// Hosts the bundled graph page in WebView2. Security: content is served only from a virtual host mapped to the
    /// extension's local web folder; every other navigation, request, popup and host object is blocked; messages are
    /// accepted only from that origin and validated by <see cref="BridgeProtocol"/>.
    /// </summary>
    public sealed class GraphHostView : UserControl
    {
        public const string VirtualHost = "xora.local";
        private const string Origin = "https://" + VirtualHost + "/";

        private readonly Grid grid = new Grid();
        private WebView2 webView = new WebView2();
        private readonly TextBlock fallback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24), Visibility = Visibility.Collapsed };
        private readonly Queue<string> pending = new Queue<string>();
        private readonly string startPage;
        private readonly bool customProtocol;
        private bool pageReady;

        public GraphHostView()
            : this("index.html", false)
        {
        }

        /// <param name="startPage">Page under the web root to load (e.g. <c>ude/index.html</c>).</param>
        /// <param name="customProtocol">True: messages are not validated by <see cref="BridgeProtocol"/> but raised as
        /// <see cref="RawMessageReceived"/> (origin- and size-checked) for the owner's own validator.</param>
        public GraphHostView(string startPage, bool customProtocol)
        {
            this.startPage = string.IsNullOrEmpty(startPage) ? "index.html" : startPage;
            this.customProtocol = customProtocol;
            grid.Children.Add(webView);
            grid.Children.Add(fallback);
            Content = grid;
        }

        /// <summary>Raised on the UI thread for each validated message from the page.</summary>
        public event EventHandler<BridgeMessage> MessageReceived;

        /// <summary>Custom protocol only: raised on the UI thread with the JSON of each message from the page's origin.</summary>
        public event EventHandler<string> RawMessageReceived;

        /// <summary>Raised for rejected messages and WebView2 failures (for logging).</summary>
        public event EventHandler<string> Diagnostic;

        public bool IsReady { get; private set; }

        public async Task InitializeAsync(string webRoot, string userDataFolder, bool enableDevTools)
        {
            if (IsReady)
            {
                return;
            }

            try
            {
                await CreateCoreAsync(userDataFolder);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidOperationException)
            {
                // The shared data folder is in use by another Visual Studio running a different WebView2 runtime version
                // (two instances, or a runtime update while one is open). Use a folder of this process's own instead.
                var own = userDataFolder + "-" + System.Diagnostics.Process.GetCurrentProcess().Id;
                Diagnostic?.Invoke(this, "WebView2 could not use " + userDataFolder + " (" + ex.Message + "); retrying with " + own);
                try
                {
                    // A control that failed to initialize cannot take another environment: start with a fresh one.
                    var index = grid.Children.IndexOf(webView);
                    grid.Children.Remove(webView);
                    webView.Dispose();
                    webView = new WebView2();
                    grid.Children.Insert(Math.Max(0, index), webView);
                    await CreateCoreAsync(own);
                }
                catch (Exception retry) when (retry is WebView2RuntimeNotFoundException || retry is FileNotFoundException || retry is DllNotFoundException || retry is InvalidOperationException || retry is System.Runtime.InteropServices.COMException)
                {
                    ShowFallback("Xora could not start the Microsoft Edge WebView2 Runtime.\n\n" + retry.Message);
                    Diagnostic?.Invoke(this, "WebView2 initialization failed: " + retry);
                    return;
                }
            }
            catch (Exception ex) when (ex is WebView2RuntimeNotFoundException || ex is FileNotFoundException || ex is DllNotFoundException)
            {
                ShowFallback("Xora needs the Microsoft Edge WebView2 Runtime to draw its views.\n\n" + ex.Message);
                Diagnostic?.Invoke(this, "WebView2 initialization failed: " + ex);
                return;
            }

            var core = webView.CoreWebView2;
            var settings = core.Settings;
            settings.AreDevToolsEnabled = enableDevTools;
            settings.AreDefaultContextMenusEnabled = enableDevTools;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsWebMessageEnabled = true;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = enableDevTools;

            core.SetVirtualHostNameToFolderMapping(VirtualHost, webRoot, CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (s, e) =>
            {
                if (!e.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    Diagnostic?.Invoke(this, "Blocked navigation to " + e.Uri);
                }
            };
            core.NewWindowRequested += (s, e) => e.Handled = true;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (s, e) =>
            {
                if (!e.Request.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase) && !e.Request.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked by Xora", string.Empty);
                }
            };
            core.WebMessageReceived += OnWebMessageReceived;
            core.ProcessFailed += (s, e) => Diagnostic?.Invoke(this, "WebView2 process failed: " + e.ProcessFailedKind);

            webView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            IsReady = true;
            core.Navigate(Origin + startPage);
        }

        private async Task CreateCoreAsync(string userDataFolder)
        {
            Directory.CreateDirectory(userDataFolder);
            var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await webView.EnsureCoreWebView2Async(environment);
        }

        /// <summary>Sends a message to the page (queued until the page reports ready). Call on the UI thread.</summary>
        public void Post(object payload)
        {
            var json = BridgeProtocol.Serialize(payload);
            if (!pageReady)
            {
                pending.Enqueue(json);
                return;
            }

            webView.CoreWebView2?.PostWebMessageAsJson(json);
        }

        public void SetBackground(Color color) => Background = new SolidColorBrush(color);

        /// <summary>Reloads the page from disk (development aid; the page re-sends "ready").</summary>
        public void Reload()
        {
            if (webView.CoreWebView2 == null)
            {
                return;
            }

            pageReady = false;
            webView.CoreWebView2.Reload();
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (!e.Source.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
            {
                Diagnostic?.Invoke(this, "Ignored message from " + e.Source);
                return;
            }

            string json;
            try
            {
                json = e.WebMessageAsJson;
            }
            catch (ArgumentException)
            {
                return;
            }

            if (customProtocol)
            {
                if (json == null || json.Length > 64 * 1024)
                {
                    Diagnostic?.Invoke(this, "Rejected oversized page message");
                    return;
                }

                if (json.Contains("\"type\":\"ready\""))
                {
                    MarkReady();
                }

                RawMessageReceived?.Invoke(this, json);
                return;
            }

            if (!BridgeProtocol.TryParse(json, out var message, out var error))
            {
                Diagnostic?.Invoke(this, "Rejected page message (" + error + ")");
                return;
            }

            if (message.Type == "ready")
            {
                MarkReady();
            }

            MessageReceived?.Invoke(this, message);
        }

        private void MarkReady()
        {
            pageReady = true;
            while (pending.Count > 0)
            {
                webView.CoreWebView2.PostWebMessageAsJson(pending.Dequeue());
            }
        }

        /// <summary>Posts already-serialized JSON (custom protocol owners serialize on their own thread).</summary>
        public void PostJson(string json)
        {
            if (!pageReady)
            {
                pending.Enqueue(json);
                return;
            }

            webView.CoreWebView2?.PostWebMessageAsJson(json);
        }

        private void ShowFallback(string text)
        {
            webView.Visibility = Visibility.Collapsed;
            fallback.Text = text;
            fallback.Visibility = Visibility.Visible;
        }
    }
}

