using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Veldisk
{
    internal sealed class DesktopWindow : Form
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr window, int key, ref int enabled, int size);

        [DllImport("user32.dll")]
        static extern bool IsWindowEnabled(IntPtr window);

        readonly Uri origin;
        readonly string profile;
        readonly bool english;
        readonly Action<Action<string>> onReady;
        readonly Label message;
        readonly Button retry;
        WebView2 view;
        string target;
        bool available;
        bool checkingClose;
        bool confirmed;
        int downloads;
        int pendingDownloads;
        readonly Timer sleep = new Timer();
        bool minimized;
        bool sleeping;
        int visibilityGeneration;
        int activityGeneration;
        ulong? navigation;

#if DESKTOP_SMOKE
        const int SleepDelay = 900, RetryDelay = 400;
#else
        const int SleepDelay = 90 * 1000, RetryDelay = 30 * 1000;
#endif

        public static void Run(string url, string profile, string loader, bool english, Action<Action<string>> onReady)
        {
            var origin = new Uri(url);
            if (!TrustedOrigin(origin) || !origin.AbsolutePath.StartsWith("/space/", StringComparison.Ordinal)) return;
            CoreWebView2Environment.SetLoaderDllFolderPath(loader);
            using (var form = new DesktopWindow(origin, profile, english, onReady))
                Application.Run(form);
        }

        static bool TrustedOrigin(Uri origin)
        {
            if (!String.IsNullOrEmpty(origin.UserInfo) || !origin.IsAbsoluteUri) return false;
#if DESKTOP_SMOKE
            if (origin.Scheme == "http" && origin.Host == "127.0.0.1") return true;
#endif
            return origin.Scheme == Uri.UriSchemeHttps && origin.HostNameType == UriHostNameType.Dns;
        }

        static bool SameSite(Uri origin, Uri destination)
        {
            return destination.Scheme == origin.Scheme && destination.Port == origin.Port &&
                destination.IdnHost == origin.IdnHost && String.IsNullOrEmpty(destination.UserInfo);
        }

        static bool DeliveryDownload(Uri uri)
        {
            if (uri.AbsolutePath != "/_space/api/delivery-download" || uri.Fragment.Length != 0) return false;
            string q = uri.Query;
            if (q.Length != 68 || !q.StartsWith("?id=", StringComparison.Ordinal)) return false;
            for (int i = 4; i < q.Length; i++)
                if (!(q[i] >= '0' && q[i] <= '9' || q[i] >= 'a' && q[i] <= 'f')) return false;
            return true;
        }

        internal static bool Portal(Uri origin, string url, bool navigation)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || !SameSite(origin, uri)) return false;
            string path = uri.AbsolutePath;
            return path.StartsWith("/space/", StringComparison.Ordinal) ||
                (!navigation && path.StartsWith("/_space/", StringComparison.Ordinal)) ||
                path == "/_space/api/download" || path == "/_space/api/zip" || DeliveryDownload(uri);
        }

        internal static bool AllowedDownload(Uri origin, string url)
        {
            if (String.IsNullOrEmpty(url)) return false;
            bool blob = url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
            Uri uri;
            if (!Uri.TryCreate(blob ? url.Substring(5) : url, UriKind.Absolute, out uri) || !SameSite(origin, uri))
                return false;
            return blob || uri.AbsolutePath == "/_space/api/download" || uri.AbsolutePath == "/_space/api/zip" || DeliveryDownload(uri);
        }

        internal static string ResumeAddress(Uri origin, string address)
        {
            Uri uri;
            if (String.IsNullOrEmpty(address) || address.Length > 16384 ||
                !Uri.TryCreate(address, UriKind.Absolute, out uri) ||
                !SameSite(origin, uri) || uri.AbsolutePath != "/space/") return null;
            string query = uri.Query;
            if (query.EndsWith("&resume=1", StringComparison.Ordinal))
                query = query.Substring(0, query.Length - "&resume=1".Length);
            if (query != "?lang=en&desktop=1" && query != "?lang=ru&desktop=1") return null;
            return uri.GetLeftPart(UriPartial.Path) + query + "&resume=1" + uri.Fragment;
        }

        DesktopWindow(Uri origin, string profile, bool english, Action<Action<string>> onReady)
        {
            this.origin = origin;
            this.profile = profile;
            this.english = english;
            this.onReady = onReady;
            target = origin.AbsoluteUri;
            Text = "Veldisk  ·  " + origin.Authority;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 10);
            BackColor = Color.FromArgb(32, 32, 32);
            ForeColor = Color.White;
            StartPosition = FormStartPosition.Manual;
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            float dpi;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;
            int width = Math.Min((int)(1200 * dpi), area.Width * 95 / 100);
            int height = Math.Min((int)(820 * dpi), area.Height * 95 / 100);
            MinimumSize = new Size(Math.Min(width, (int)(520 * dpi)), Math.Min(height, (int)(420 * dpi)));
            Bounds = new Rectangle(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
            message = new Label { ForeColor = Color.Gainsboro, AutoSize = false, TextAlign = ContentAlignment.MiddleCenter };
            retry = new Button { Text = L("Повторить", "Retry"), Visible = false, FlatStyle = FlatStyle.Flat,
                ForeColor = Color.FromArgb(16, 29, 42), BackColor = Color.FromArgb(111, 204, 248),
                Cursor = Cursors.Hand, Size = new Size((int)(164 * dpi), (int)(40 * dpi)) };
            retry.FlatAppearance.BorderSize = 0;
            retry.Click += async delegate { await Connect(); };
            Controls.Add(message);
            Controls.Add(retry);
            EventHandler layout = delegate
            {
                message.Bounds = new Rectangle(24, ClientSize.Height / 2 - (int)(78 * dpi),
                    ClientSize.Width - 48, (int)(86 * dpi));
                retry.Location = new Point((ClientSize.Width - retry.Width) / 2, ClientSize.Height / 2 + (int)(20 * dpi));
            };
            Resize += layout;
            sleep.Tick += PrepareSleep;
            Disposed += delegate { sleep.Dispose(); };
            Resize += WindowResized;
            layout(this, EventArgs.Empty);
#if DESKTOP_SMOKE
            ShowInTaskbar = false;
            Opacity = 0;
#endif
        }

        string L(string ru, string en) { return english ? en : ru; }

        protected override void OnHandleCreated(EventArgs args)
        {
            base.OnHandleCreated(args);
            int dark = 1;
            if (DwmSetWindowAttribute(Handle, 20, ref dark, 4) != 0)
                DwmSetWindowAttribute(Handle, 19, ref dark, 4);
        }

        protected override async void OnShown(EventArgs args)
        {
            base.OnShown(args);
            if (onReady != null) onReady(Dispatch);
            await Connect();
        }

        void Dispatch(string url)
        {
            if (url != null && !Portal(origin, url, true)) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed || Disposing) return;
                    if (url == null) { Close(); return; }
                    activityGeneration++;
                    target = url;
                    bool navigate = available;
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Activate();
                    if (navigate && available)
                    {
                        view.CoreWebView2.Navigate(target);
                        view.Focus();
                    }
                }));
            }
            catch (InvalidOperationException) { }
        }

        async void WindowResized(object sender, EventArgs args)
        {
            if (IsDisposed || Disposing) return;
            bool next = WindowState == FormWindowState.Minimized;
            if (minimized == next) return;
            minimized = next;
            visibilityGeneration++;
            sleep.Stop();
            SetMemoryTarget();
            if (minimized)
            {
                sleep.Interval = SleepDelay;
                sleep.Start();
            }
            else if (sleeping)
            {
                sleeping = false;
                await Connect();
            }
        }

        bool CanSleep(WebView2 browser)
        {
            return minimized && WindowState == FormWindowState.Minimized && !checkingClose &&
                !IsDisposed && !Disposing && IsHandleCreated && IsWindowEnabled(Handle) &&
                available && browser != null && browser == view && !browser.IsDisposed &&
                downloads == 0 && pendingDownloads == 0 && !navigation.HasValue;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr process);

        async void ReclaimWindow(int generation)
        {
            // Let disposal and COM callbacks finish before releasing the dormant host.
            await Task.Delay(1500);
            if (IsDisposed || Disposing || !sleeping || !minimized || view != null ||
                generation != visibilityGeneration || downloads != 0 || pendingDownloads != 0) return;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
            if (Environment.WorkingSet > 12 * 1024 * 1024) EmptyWorkingSet(GetCurrentProcess());
        }

        async void PrepareSleep(object sender, EventArgs args)
        {
            sleep.Stop();
            int generation = visibilityGeneration;
            int activity = activityGeneration;
            var browser = view;
            try
            {
                if (!CanSleep(browser)) return;
                var core = browser.CoreWebView2;
                string source = core.Source;
                string resume = ResumeAddress(origin, source);
                if (resume == null) return;

                // Only an explicit acknowledgement from this exact page permits disposal.
                string allowed = await core.ExecuteScriptAsync("window.veldiskPrepareSleep?.()");
                await Task.Yield();
                if (allowed != "true" || generation != visibilityGeneration || activity != activityGeneration ||
                    !CanSleep(browser) || core.Source != source) return;
                target = resume;
                available = false;
                sleeping = true;
                view = null;
                browser.Dispose();
                ReclaimWindow(generation);
            }
            catch (InvalidOperationException) { }
            catch (OperationCanceledException) { }
            catch (COMException) { }
            catch (NotImplementedException) { }
            finally
            {
                if (!IsDisposed && !Disposing && minimized && !sleeping && generation == visibilityGeneration)
                {
                    sleep.Interval = RetryDelay;
                    sleep.Start();
                }
            }
        }

        CoreWebView2MemoryUsageTargetLevel memoryTarget;

        // This is a hint only. Suspending the renderer would interrupt transfers.
        void SetMemoryTarget()
        {
            if (!available || view == null || view.IsDisposed) return;
            var target = WindowState == FormWindowState.Minimized
                ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
            if (memoryTarget == target) return;
            try
            {
                view.CoreWebView2.MemoryUsageTargetLevel = target;
                memoryTarget = target;
            }
            catch (NotImplementedException) { } // Older Evergreen runtime.
            catch (InvalidOperationException) { }
            catch (COMException) { }
        }

        async Task Connect()
        {
            retry.Visible = false;
            navigation = null;
            message.Visible = true;
            message.Text = L("Открываем Veldisk…", "Opening Veldisk…");
            available = false;
            if (view != null) view.Dispose();
            var browser = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
            view = browser;
            Controls.Add(browser);
            browser.SendToBack();
            try
            {
                var options = new CoreWebView2EnvironmentOptions { Language = english ? "en-US" : "ru-RU" };
                var env = await CoreWebView2Environment.CreateAsync(null, profile, options);
                if (browser.IsDisposed) return;
                await browser.EnsureCoreWebView2Async(env);
                if (browser.IsDisposed) return;
                var core = browser.CoreWebView2;
                core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
                core.Profile.IsPasswordAutosaveEnabled = false;
                core.Profile.IsGeneralAutofillEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.IsBuiltInErrorPageEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.BasicAuthenticationRequested += (s, e) => e.Cancel = true;
                core.PermissionRequested += (s, e) => e.State = CoreWebView2PermissionState.Deny;
                core.LaunchingExternalUriScheme += (s, e) => e.Cancel = true;
                core.FrameNavigationStarting += (s, e) => e.Cancel = true;
                core.NewWindowRequested += (s, e) => e.Handled = true;
                core.NavigationStarting += delegate(object s, CoreWebView2NavigationStartingEventArgs e)
                {
                    if (browser != view || !Portal(origin, e.Uri, true)) { e.Cancel = true; return; }
                    activityGeneration++;
                    navigation = e.NavigationId;
                };
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                    CoreWebView2WebResourceRequestSourceKinds.All);
                core.WebResourceRequested += delegate(object s, CoreWebView2WebResourceRequestedEventArgs e)
                {
                    if (!Portal(origin, e.Request.Uri, false) && !AllowedDownload(origin, e.Request.Uri))
                        e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "");
                };
                core.DownloadStarting += (s, e) => SaveDownload(browser, e);
                core.ProcessFailed += delegate(object s, CoreWebView2ProcessFailedEventArgs e)
                {
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                        e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                        Error(browser, L("Окно Veldisk перестало отвечать.", "The Veldisk window stopped responding."));
                };
                core.NavigationCompleted += delegate(object s, CoreWebView2NavigationCompletedEventArgs e)
                {
                    if (browser != view || browser.IsDisposed || !available) return;
                    if (navigation == e.NavigationId) navigation = null;
                    if (e.IsSuccess)
                    {
                        message.Visible = false;
                        browser.BringToFront();
                        browser.Focus();
                    }
                    else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled &&
                             e.WebErrorStatus != CoreWebView2WebErrorStatus.ConnectionAborted)
                        Error(browser, L("Не удалось открыть сервер. Проверьте подключение и повторите попытку.",
                                         "Could not reach the server. Check your connection and try again."));
                };
                memoryTarget = CoreWebView2MemoryUsageTargetLevel.Normal;
                available = true;
                SetMemoryTarget();
                core.Navigate(target);
            }
            catch (Exception)
            {
                Error(browser, L("Для окна Veldisk нужен Microsoft Edge WebView2 Runtime.\r\nУстановите или обновите его и повторите попытку.",
                                 "Veldisk requires Microsoft Edge WebView2 Runtime.\r\nInstall or update it and try again."));
            }
        }

        void Error(WebView2 browser, string text)
        {
            if (IsDisposed || browser.IsDisposed || browser != view) return;
            available = false;
            browser.Visible = false;
            message.Text = text;
            message.Visible = retry.Visible = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (confirmed || e.Cancel || e.CloseReason != CloseReason.UserClosing || (!available && downloads == 0)) return;
            e.Cancel = true;
            if (checkingClose) return;
            checkingClose = true;
            BeginInvoke(new Action(CheckTransfers));
        }

        async void CheckTransfers()
        {
            bool busy = false;
            try
            {
                if (available)
                {
                    var query = view.CoreWebView2.ExecuteScriptAsync("window.veldiskBusy?.() === true");
                    busy = await Task.WhenAny(query, Task.Delay(1500)) != query || await query == "true";
                }
            }
            catch (Exception) { busy = true; }
            if (IsDisposed || Disposing) return;
            if ((busy || downloads > 0) && MessageBox.Show(this,
                L("Закрытие окна может прервать передачу файлов. Закрыть Veldisk?",
                  "Closing this window may interrupt file transfers. Close Veldisk?"),
                "Veldisk", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                checkingClose = false;
                return;
            }
            confirmed = true;
            Close();
        }

        internal static bool NetworkInterruption(CoreWebView2DownloadInterruptReason reason)
        {
            return reason == CoreWebView2DownloadInterruptReason.NetworkDisconnected ||
                   reason == CoreWebView2DownloadInterruptReason.NetworkTimeout ||
                   reason == CoreWebView2DownloadInterruptReason.NetworkFailed ||
                   reason == CoreWebView2DownloadInterruptReason.NetworkServerDown;
        }

        void WatchDownload(WebView2 browser, CoreWebView2DownloadOperation operation)
        {
            bool delivery = DeliveryDownload(new Uri(operation.Uri));
            int retries = 0;
            bool pending = false, done = false;
            EventHandler<object> changed = null;
            changed = async delegate
            {
                if (done || pending) return;
                pending = true;
                try
                {
                    while (delivery && retries < 3 && operation.State == CoreWebView2DownloadState.Interrupted &&
                        NetworkInterruption(operation.InterruptReason))
                    {
                        await Task.Delay(1500 << retries++);
                        if (browser != view || browser.IsDisposed || IsDisposed) break;
                        if (operation.State != CoreWebView2DownloadState.Interrupted ||
                            !NetworkInterruption(operation.InterruptReason) || !operation.CanResume) break;
                        operation.Resume();
                    }
                    if (operation.State == CoreWebView2DownloadState.InProgress) return;
                }
                catch (InvalidOperationException) { }
                catch (COMException) { }
                finally { pending = false; }
                done = true;
                downloads--;
                try { operation.StateChanged -= changed; }
                catch (InvalidOperationException) { }
                catch (COMException) { }
            };
            operation.StateChanged += changed;
            downloads++;
            changed(operation, EventArgs.Empty);
        }

        void SaveDownload(WebView2 browser, CoreWebView2DownloadStartingEventArgs e)
        {
            if (!available || browser != view || !AllowedDownload(origin, e.DownloadOperation.Uri))
            {
                e.Cancel = true;
                return;
            }
            activityGeneration++;
            pendingDownloads++;
            var deferral = e.GetDeferral();
            var file = e.ResultFilePath;
            BeginInvoke(new Action(delegate
            {
                using (deferral)
                {
                    try
                    {
                        using (var prompt = new SaveFileDialog { FileName = Path.GetFileName(file),
                            AddExtension = false, RestoreDirectory = true, OverwritePrompt = true })
                        {
                            if (prompt.ShowDialog(this) != DialogResult.OK) { e.Cancel = true; return; }
                            e.ResultFilePath = prompt.FileName;
                            var operation = e.DownloadOperation;
                            WatchDownload(browser, operation);
                        }
                    }
                    catch (Exception) { e.Cancel = true; }
                    finally { pendingDownloads--; }
                }
            }));
        }
    }
}
