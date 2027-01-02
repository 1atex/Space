using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
#if DESKTOP_SMOKE
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;
#else
using Veldisk;
#endif

namespace SpaceDrive
{
    internal static class DesktopTests
    {
        static void Check(bool allowed)
        {
            if (!allowed) throw new Exception("Desktop policy test failed");
        }

        [STAThread]
        static void Main(string[] args)
        {
#if !DESKTOP_SMOKE
            var origin = new Uri("https://disk.example.org:3443/space/?desktop=1#files");
            foreach (string url in new[] {"/space/?lang=en#team", "/space/connect.html?desktop=1", "/_space/api/download?path=photo"})
                Check(DesktopWindow.Portal(origin, "https://disk.example.org:3443" + url, true));
            foreach (string url in new[] { "https://disk.example.org/space/", "http://disk.example.org:3443/space/",
                "javascript:alert(1)", "file:///C:/Windows/", "data:text/html,hi", "https://disk.example.org.evil.test:3443/space/",
                "https://nobody@disk.example.org:3443/space/", "https://disk.example.org:3443/space/../private",
                "https://disk.example.org:3443/_space/api/profile", "space-drive://connect/disk.example.org" })
                Check(!DesktopWindow.Portal(origin, url, true));
            Check(DesktopWindow.Portal(origin, "https://disk.example.org:3443/_space/api/profile", false));
            Check(DesktopWindow.AllowedDownload(origin, "blob:https://disk.example.org:3443/abcd"));
            Check(DesktopWindow.AllowedDownload(origin, "https://disk.example.org:3443/_space/api/zip?path=x"));
            Check(!DesktopWindow.AllowedDownload(origin, "blob:https://other.example.org/abcd"));
            Check(!DesktopWindow.AllowedDownload(origin, "https://disk.example.org:3443/space/Space.exe"));
            const string page = "https://disk.example.org:3443/space/?lang=ru&desktop=1";
            string delivery = "https://disk.example.org:3443/_space/api/delivery-download?id=" + new string('b', 64);
            Check(DesktopWindow.AllowedDownload(origin, delivery) && DesktopWindow.Portal(origin, delivery, true));
            Check(DesktopWindow.NetworkInterruption(Microsoft.Web.WebView2.Core.CoreWebView2DownloadInterruptReason.NetworkDisconnected));
            Check(!DesktopWindow.NetworkInterruption(Microsoft.Web.WebView2.Core.CoreWebView2DownloadInterruptReason.UserCanceled));
            foreach(string bad in new[]{delivery.Substring(0,delivery.Length-1), delivery+"&extra=1",
                delivery.Replace("disk.example.org","other.example.org"),delivery.Replace("?id=","?id=z")})
                Check(!DesktopWindow.AllowedDownload(origin,bad) && !DesktopWindow.Portal(origin,bad,true));
            Check(DesktopWindow.ResumeAddress(origin,page+"#delivery/sent")==page+"&resume=1#delivery/sent");
            const string resumed = page + "&resume=1#files/Studio%20A";
            Check(DesktopWindow.ResumeAddress(origin, page + "#files/Studio%20A") == resumed);
            Check(DesktopWindow.ResumeAddress(origin, resumed) == resumed);
            foreach (string url in new[] { page.Replace(":3443", ""), page.Replace("https://", "http://"),
                page.Replace("disk.example.org", "other.example.org"), page + "&code=abc",
                page.Replace("/space/", "/space/connect.html"), page.Replace("&desktop=1", "") })
                Check(DesktopWindow.ResumeAddress(origin, url) == null);
            Console.WriteLine("OK desktop origin, resume address, router and download policy");
#else
            if (args.Length != 1) throw new ArgumentException();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Smoke(args[0]);
#endif
        }

#if DESKTOP_SMOKE
        // Include helpers without a --user-data-dir flag and remember them even
        // if their parent exits between snapshots. Never stop any processes.
        static int ProfileProcesses(string profile, Dictionary<uint, string> seen)
        {
            string prefix = Path.Combine(profile, "Data", "Profiles") + Path.DirectorySeparatorChar;
            var parents = new Dictionary<uint, uint>();
            var started = new Dictionary<uint, string>();
            using (var query = new ManagementObjectSearcher(
                "SELECT ProcessId,ParentProcessId,CreationDate,CommandLine FROM Win32_Process WHERE Name='msedgewebview2.exe'"))
            using (var rows = query.Get())
            foreach (ManagementObject row in rows)
            using (row)
            {
                uint id = (uint)row["ProcessId"];
                started[id] = (string)row["CreationDate"];
                parents[id] = (uint)row["ParentProcessId"];
                string cmd = (string)row["CommandLine"];
                if (cmd != null && cmd.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    seen[id] = started[id];
            }
            int previous;
            do
            {
                previous = seen.Count;
                foreach (var pair in parents)
                    if (seen.ContainsKey(pair.Value) && !seen.ContainsKey(pair.Key))
                        seen[pair.Key] = started[pair.Key];
            } while (previous != seen.Count);
            int active = 0;
            foreach (var pair in started)
                if (seen.ContainsKey(pair.Key) && seen[pair.Key] == pair.Value) active++;
            return active;
        }

        static object Renderer(Form form)
        {
            foreach (Control control in form.Controls)
            {
                var property = control.GetType().GetProperty("CoreWebView2");
                if (property != null) return property.GetValue(control, null);
            }
            throw new Exception("No live WebView2 control.");
        }

        static void Script(Form form, string script)
        {
            var result = (Task<string>)form.Invoke(new Func<Task<string>>(delegate {
                object core = Renderer(form);
                return (Task<string>)core.GetType().GetMethod("ExecuteScriptAsync")
                    .Invoke(core, new object[] { script });
            }));
            Check(result.Wait(4000) && result.Result == "true");
        }

        static void WaitForUnload(Form form, string profile, Dictionary<uint, string> processes)
        {
            var elapsed = Stopwatch.StartNew();
            for (;;)
            {
                bool gone = (bool)form.Invoke(new Func<bool>(delegate {
                    foreach (Control control in form.Controls)
                        if (control.GetType().GetProperty("CoreWebView2") != null) return false;
                    return true;
                }));
                if (gone && ProfileProcesses(profile, processes) == 0) break;
                if (elapsed.ElapsedMilliseconds > 12000) throw new Exception("Renderer remained after sleep.");
                Thread.Sleep(125);
            }
            Thread.Sleep(1800);
            Console.WriteLine("Sleeping smoke host working set {0:F1} MiB", Environment.WorkingSet / 1048576.0);
            Console.WriteLine("OK minimized window released all WebView2 processes after {0} ms including test delay", elapsed.ElapsedMilliseconds);
        }

        static void Smoke(string profile)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string origin = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
            var first = new ManualResetEvent(false);
            var second = new ManualResetEvent(false);
            var denied = new ManualResetEvent(false);
            var restored = new ManualResetEvent(false);
            var redirected = new ManualResetEvent(false);
            var processes = new Dictionary<uint, string>();
            Exception failure = null;
            bool passed = false;
            Task.Run(delegate
            {
                try
                {
                    for (;;)
                    {
                        using (var socket = listener.AcceptTcpClient())
                        using (var stream = socket.GetStream())
                        using (var reader = new StreamReader(stream))
                        {
                            string line = reader.ReadLine();
                            if (line == null) continue;
                            while (!String.IsNullOrEmpty(reader.ReadLine())) { }
                            if (line.Contains("/_space/api/first")) first.Set();
                            if (line.Contains("/_space/api/second")) second.Set();
                            if (line.Contains("/_space/api/denied")) denied.Set();
                            if (line.Contains("/_space/api/restored")) restored.Set();
                            if (line.Contains("/_space/api/redirected")) redirected.Set();
                            string html = @"<script>
                                const signal = path => fetch('/_space/api/' + path);
                                if (location.search === '?first') signal('first');
                                else if (location.hash === '#history') signal('redirected');
                                else if (location.search === '?lang=en&desktop=1&resume=1') {
                                    if (location.hash === '#files/Studio%20A' && localStorage.getItem('saved') === 'yes') signal('restored');
                                    window.veldiskPrepareSleep = () => true;
                                } else {
                                    history.replaceState(null, '', '#files/Studio%20A');
                                    window.veldiskPrepareSleep = () => {
                                        if (!window.ready) { signal('denied'); return false; }
                                        localStorage.setItem('saved', 'yes');
                                        return true;
                                    };
                                    signal('second');
                                }
                            </script>";
                            string response = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: text/html\r\nContent-Length: " + html.Length + "\r\n\r\n" + html;
                            byte[] bytes = Encoding.ASCII.GetBytes(response);
                            stream.Write(bytes, 0, bytes.Length);
                        }
                    }
                }
                catch (SocketException) { }
                catch (IOException) { }
            });
            DesktopHost.Run(origin + "/space/?first", profile, true, delegate(Action<string> handler)
            {
                Task.Run(delegate
                {
                    if (first.WaitOne(18000))
                    {
                        handler(origin + "/space/?lang=en&desktop=1#files");
                        passed = second.WaitOne(7000);
                    }
                    if (!passed)
                    {
                        var form = Application.OpenForms[0];
                        form.Invoke(new Action(delegate
                        {
                            foreach (Control control in form.Controls)
                                if (control is Label) Console.WriteLine(control.Text);
                        }));
                    }
                    try
                    {
                        if (passed)
                        {
                            var form = Application.OpenForms[0];
                            form.Invoke(new Action(delegate {
                                var core = Renderer(form);
                                var target = core.GetType().GetProperty("MemoryUsageTargetLevel");
                                form.WindowState = FormWindowState.Minimized;
                                Check(target.GetValue(core, null).ToString() == "Low");
                                form.WindowState = FormWindowState.Normal;
                                Check(target.GetValue(core, null).ToString() == "Normal");
                                Console.WriteLine("OK minimized memory target Low, restored Normal");
                                form.WindowState = FormWindowState.Minimized;
                            }));
                            if (!denied.WaitOne(8000)) throw new Exception("No sleep eligibility request.");
                            Thread.Sleep(600);
                            Check(ProfileProcesses(profile, processes) > 0);
                            var downloads = form.GetType().GetField("downloads",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                            form.Invoke(new Action(delegate { downloads.SetValue(form, 1); }));
                            Script(form, "window.ready=true");
                            Thread.Sleep(1000);
                            Script(form, "localStorage.getItem('saved') === null");
                            form.Invoke(new Action(delegate { downloads.SetValue(form, 0); }));
                            Console.WriteLine("OK simulated active download prevents disposal");
                            WaitForUnload(form, profile, processes);
                            form.Invoke(new Action(delegate { form.WindowState = FormWindowState.Normal; }));
                            if (!restored.WaitOne(8000)) throw new Exception("Failed to restore the saved route.");
                            Console.WriteLine("OK busy page kept alive, route and stored state restored");
                            form.Invoke(new Action(delegate { form.WindowState = FormWindowState.Minimized; }));
                            WaitForUnload(form, profile, processes);
                            handler(origin + "/space/?lang=en&desktop=1#history");
                            if (!redirected.WaitOne(8000)) throw new Exception("Explicit navigation did not wake the app.");
                            Console.WriteLine("OK new target takes precedence on wake");
                            form.Invoke(new Action(delegate { form.WindowState = FormWindowState.Minimized; }));
                            Thread.Sleep(1500);
                            Script(form, "window.veldiskPrepareSleep = () => { throw Error('busy') }; true");
                            Thread.Sleep(850);
                            Script(form, "location.hash === '#history'");
                            Console.WriteLine("OK old portal and script errors keep the page alive");
                        }
                        if (passed && ProfileProcesses(profile, processes) == 0)
                            throw new Exception("No WebView2 processes found for the live smoke profile.");
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { handler(null); }
                });
            });
            listener.Stop();
            if (failure != null) throw failure;
            Check(passed);
            Console.WriteLine("OK embedded WebView2 loaded, navigated from another thread and closed");
            var elapsed = Stopwatch.StartNew();
            int active;
            while ((active = ProfileProcesses(profile, processes)) != 0)
            {
                if (elapsed.ElapsedMilliseconds > 10000)
                    throw new Exception(active + " WebView2 processes remained after closing the smoke window.");
                Thread.Sleep(150);
            }
            Console.WriteLine("OK all {0} smoke WebView2 processes exited within {1} ms of close",
                              processes.Count, elapsed.ElapsedMilliseconds);
        }
#endif
    }
}
