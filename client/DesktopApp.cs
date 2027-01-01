using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class AppServer : Surface
    {
        internal string Address { get; private set; }

        internal AppServer() : base(334)
        {
            string caption = Lang.T("Адрес сервера", "Server address");
            LabelAt(caption, 24, 106, 400, 40, 17, true);
            var field = new TextBox { Bounds = new System.Drawing.Rectangle(26, 160, 396, 32),
                Font = Type(11), AccessibleName = caption, MaxLength = 4096 };
            Controls.Add(field);
            var feedback = LabelAt(Lang.T("Введите адрес, например drive.example.org.",
                "Enter a server address, such as drive.example.org."), 26, 196, 396, 54);
            var cancel = Btn(Lang.T("Отмена", "Cancel"), 26, 263, 125);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            var open = Btn(Lang.T("Открыть приложение", "Open app"), 160, 263, 262, true);
            AcceptButton = open;
            open.Click += delegate {
                try { Address = AccountApi.Address(field.Text); DialogResult = DialogResult.OK; }
                catch (InvalidDataException ex) { feedback.ForeColor = error; feedback.Text = ex.Message; field.Focus(); }
            };
            ActiveControl = field;
        }
    }

    internal static class DesktopApp
    {
        static readonly object gate = new object();
        static Process window;
        static string account;
        internal static bool IsOpen
        {
            get { lock (gate) { return window != null && !window.HasExited; } }
        }

        internal static string Target(string server, string url, bool english)
        {
            Uri u;
            if (String.IsNullOrEmpty(url) || url.Length > 16384 || url.Any(Char.IsControl) ||
                url.Contains("\\") || !Uri.TryCreate(url, UriKind.Absolute, out u) ||
                u.Scheme != "https" || u.UserInfo.Length != 0 ||
                !String.Equals(u.Authority, server, StringComparison.OrdinalIgnoreCase) ||
                u.AbsolutePath != "/space/" ||
                (u.Query != "" && u.Query != "?lang=en" && u.Query != "?lang=ru" &&
                 u.Query != "?lang=en&desktop=1" && u.Query != "?lang=ru&desktop=1"))
                throw new InvalidDataException("Invalid Veldisk destination.");
            return "https://" + u.Authority + "/space/?lang=" + (english ? "en" : "ru") +
                "&desktop=1" + (u.Fragment.Length > 1 ? u.Fragment : "#files");
        }

        // A private anonymous pipe carries navigation only. No account credentials or
        // selected paths are exposed in process arguments. EOF ends a detached UI.
        internal static bool Open(Profile profile, string url)
        {
            try
            {
                AccountApi.Validate(profile.server, profile.username);
                string id = Path.GetFileName(profile.Cache());
                string next = Target(profile.server, url, Lang.English);
                lock (gate)
                {
                    if (window != null && id == account && !window.HasExited)
                    {
                        try { Send(window, next); return true; }
                        catch (IOException) { }
                    }
                    Close();
                    var start = new ProcessStartInfo(Application.ExecutablePath, "--desktop-host") {
                        UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true
                    };
                    Process child = Process.Start(start);
                    window = child;
                    account = id;
                    child.Exited += delegate {
                        lock (gate)
                        {
                            if (window == child) { window = null; account = null; }
                            child.Dispose();
                        }
                    };
                    child.EnableRaisingEvents = true;
                    child.StandardInput.WriteLine(id);
                    Send(child, next);
                }
                return true;
            }
            catch (Exception)
            {
                Close();
                MessageBox.Show(Lang.T("Не удалось открыть приложение Veldisk. Проверьте подключение и повторите попытку.",
                    "Couldn't open Veldisk. Check your connection and try again."), "Veldisk");
                return false;
            }
        }

        static void Send(Process p, string url)
        {
            p.StandardInput.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(url)));
            p.StandardInput.Flush();
        }

        internal static void Close()
        {
            lock (gate)
            {
                var old = window;
                window = null;
                account = null;
                if (old == null) return;
                try { old.StandardInput.Close(); }
                catch (IOException) { }
                catch (InvalidOperationException) { }
            }
        }

#if DESKTOP_HOST
        static string Read(StreamReader reader)
        {
            var line = reader.ReadLine();
            if (line == null) return null;
            if (line.Length > 65536) throw new InvalidDataException();
            return Encoding.UTF8.GetString(Convert.FromBase64String(line));
        }

        internal static void Child()
        {
            try
            {
                var reader = new StreamReader(Console.OpenStandardInput(), Encoding.ASCII);
                var id = reader.ReadLine();
                if (id == null || id.Length != 32 || !id.All(Uri.IsHexDigit)) return;
                string first = Read(reader);
                if (first == null) return;
                Uri origin = new Uri(first);
                AccountApi.Validate(origin.Authority, "viewer");
                bool english = origin.Query.StartsWith("?lang=en", StringComparison.Ordinal);
                string start = Target(origin.Authority, first, english);
                DesktopHost.Run(start, id, english, delegate(Action<string> open) {
                    var thread = new Thread(delegate() {
                        try
                        {
                            string line;
                            while ((line = Read(reader)) != null)
                                open(Target(origin.Authority, line, english));
                        }
                        catch (Exception) { }
                        finally
                        {
                            try { open(null); }
                            catch (InvalidOperationException) { }
                        }
                    });
                    thread.IsBackground = true;
                    thread.Start();
                });
            }
            catch (Exception)
            {
                MessageBox.Show(Lang.T("Не удалось запустить окно приложения.", "Could not start the app window."), "Veldisk");
            }
        }

        internal static void Standalone(string address)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(address))
                {
                    using (var prompt = new AppServer())
                    {
                        if (prompt.ShowDialog() != DialogResult.OK) return;
                        address = prompt.Address;
                    }
                }
                string server = AccountApi.Address(address);
                DesktopHost.Run(Target(server, "https://" + server + "/space/", Lang.English),
                    "standalone", Lang.English, delegate(Action<string> ignored) { });
            }
            catch (InvalidDataException e) { MessageBox.Show(e.Message, "Veldisk"); }
            catch (Exception)
            {
                MessageBox.Show(Lang.T("Не удалось запустить окно приложения.", "Could not start the app window."), "Veldisk");
            }
        }
#endif
    }
}
