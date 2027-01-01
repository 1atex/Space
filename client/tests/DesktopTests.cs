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
            Console.WriteLine("OK desktop origin, router and download policy");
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

        static void Smoke(string profile)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            string origin = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
            var first = new ManualResetEvent(false);
            var second = new ManualResetEvent(false);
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
                            string html = "<script>fetch('/_space/api/'+location.search.substr(1))</script>";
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
                        handler(origin + "/space/?second");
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
                                foreach (Control control in form.Controls)
                                {
                                    var property = control.GetType().GetProperty("CoreWebView2");
                                    if (property == null) continue;
                                    var core = property.GetValue(control, null);
                                    var target = core.GetType().GetProperty("MemoryUsageTargetLevel");
                                    form.WindowState = FormWindowState.Minimized;
                                    Check(target.GetValue(core, null).ToString() == "Low");
                                    form.WindowState = FormWindowState.Normal;
                                    Check(target.GetValue(core, null).ToString() == "Normal");
                                    Console.WriteLine("OK minimized memory target Low, restored Normal");
                                    return;
                                }
                                throw new Exception("No live WebView2 control.");
                            }));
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
