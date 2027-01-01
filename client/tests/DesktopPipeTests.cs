using System;
using System.IO;
using System.Threading;

namespace SpaceDrive
{
    // Use the real winexe entry path and anonymous pipe with a local, offline renderer.
    internal static class DesktopHost
    {
        const string server = "drive.example.org";
        const string url = "https://" + server + "/space/?lang=ru";
        static readonly Profile account = new Profile { server = server, username = "reader" };

        static EventWaitHandle Signal(string phase)
        {
            return new EventWaitHandle(false, EventResetMode.AutoReset,
                @"Local\" + Environment.GetEnvironmentVariable("VELDISK_PIPE_TEST") + phase);
        }

        public static void Run(string target, string profile, bool english, Action<Action<string>> onReady)
        {
            using (var done = new ManualResetEvent(false))
            {
                if (profile != Path.GetFileName(account.Cache()) ||
                    !target.EndsWith("&desktop=1#files", StringComparison.Ordinal)) return;
                using (var signal = Signal("ready")) signal.Set();
                onReady(delegate(string next) {
                    if (next == null) done.Set();
                    else if (next == target.Replace("#files", "#history")) {
                        using (var signal = Signal("moved")) signal.Set();
                    }
                });
                if (done.WaitOne(12000)) using (var signal = Signal("closed")) signal.Set();
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--desktop-host") { DesktopApp.Child(); return 0; }
            Environment.SetEnvironmentVariable("VELDISK_PIPE_TEST", Guid.NewGuid().ToString("N"));
            using (var ready = Signal("ready"))
            using (var moved = Signal("moved"))
            using (var closed = Signal("closed"))
            {
                try
                {
                    if (!DesktopApp.Open(account, url + "#files") || !ready.WaitOne(5000)) return 1;
                    if (!DesktopApp.IsOpen || !DesktopApp.Open(account, url + "#history") || !moved.WaitOne(5000)) return 2;
                }
                finally { DesktopApp.Close(); }
                return closed.WaitOne(5000) && !DesktopApp.IsOpen ? 0 : 3;
            }
        }
    }
}
