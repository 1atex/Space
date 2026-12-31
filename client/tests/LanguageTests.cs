using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal static class LanguageTests
    {
        private static void Check(bool success, string what)
        {
            if (!success) throw new InvalidOperationException(what);
        }

        private static void English(Control parent)
        {
            if (parent.Visible && parent.Text != "Русский")
                Check(!Regex.IsMatch(parent.Text, "[а-яА-ЯёЁ]"), "Missing translation: " + parent.Text);
            foreach (Control child in parent.Controls) English(child);
        }

        internal static void Capture(Form window, string output, string name)
        {
            window.Opacity = 0;
            window.ShowInTaskbar = false;
            window.FormBorderStyle = FormBorderStyle.None;
            window.Show();
            window.PerformLayout();
            if (Lang.English) English(window);
            if (output == null) return;
            using (var bitmap = new Bitmap(window.Width, window.Height))
            {
                window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                bitmap.Save(Path.Combine(output, name + (Lang.English ? "-en" : "-ru") + ".png"));
            }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string output = args.Length == 0 ? null : args[0];
            var ru = CultureInfo.GetCultureInfo("ru-RU");
            var en = CultureInfo.GetCultureInfo("en-US");
            Check(!Lang.UseEnglish(null, ru) && Lang.UseEnglish(null, en), "system language");
            Check(Lang.UseEnglish("en", ru) && !Lang.UseEnglish("ru", en), "explicit preference");
            Check(!Lang.UseEnglish("invalid", ru), "invalid preference");
            var account = new Profile { drive = "X", username = "alex", server = "drive.example.org",
                capacityBytes = 120L << 30, folders = new[] {
                    new FolderQuota { name = "Studio", role = "write" },
                    new FolderQuota { name = "physical", workspaceId = "ws", workspaceName = "Films", kind = "ready" }
                }
            };
            foreach (bool english in new[] { false, true })
            {
                Check(Lang.Save(root, english), "save");
                Lang.Load(root);
                Check(Lang.English == english, "reload");
                Check(Lang.WebQuery == (english ? "?lang=en" : "?lang=ru"), "browser language hint");
                Lang.BeginMount();
                var view = new WorkspaceView(account.folders, false);
                var visible = english ? "/Films/Ready" : "/Films/Готовое";
                Check(view.Show("/physical") == visible && view.Resolve(visible) == "/physical", "workspace translation");
                using (var login = new Welcome(account, false, false, true))
                    Capture(login, output, "welcome");
                using (var ready = new ReadyRecipients("Studio", new[] { "nina", "sam", "mike" }))
                {
                    ready.Controls.OfType<CheckedListBox>().Single().SetItemChecked(0, true);
                    Capture(ready, output, "ready");
                    Check(ready.Selected.Single() == "nina", "recipient");
                }
                using (var settings = new TransferSettings()) Capture(settings, output, "speed");
                using (var notices = new NoticeOptions(23)) Capture(notices, output, "alerts");
                using (var panel = new DrivePanel(account))
                {
                    var items = new[] {
                        new ActivityEntry { Path="/Studio/Trailer.mov", User="sam", Action="upload", Done=35, Total=100 },
                        new ActivityEntry { Path="/Studio/Storyboard.pdf", User="nina", Action="replace" },
                        new ActivityEntry { Path="/Studio/Scenes", User="mike", Action="mkdir" }
                    };
                    for (int i = 0; i < items.Length; i++)
                        items[i].At = DateTimeOffset.UtcNow.AddMinutes(-11 * i).ToUnixTimeMilliseconds();
                    panel.Render(true, false, false, 36L << 30, Lang.T("Подключено", "Connected"),
                        -1, false, "", items, new[] { "sam", "nina" }, view, Lang.T("Проверить обновления", "Check for updates"));
                    Capture(panel, output, "panel");
                    Check(panel.Invite.Text == Lang.T("Пригласить", "Invite"), "invite button");
                }
                Transfers.CheckLanguage(output);
                Check(Lang.Save(root, !english), "switch");
                Check(new WorkspaceView(account.folders, false).Show("/physical") == visible, "stable paths until remount");
            }
            Console.WriteLine("OK RU and EN forms, persistent selection, system fallback and workspace path stability");
        }
    }

    internal sealed partial class Transfers
    {
        internal static void CheckLanguage(string output)
        {
            using (var form = new Transfers(null, null, null, null, null, null, null))
            {
                const long mib = 1L << 20;
                form.rates.Text = Lang.T("↑ 16 МиБ/с     ↓ 1,2 МиБ/с", "↑ 16 MiB/s     ↓ 1.2 MiB/s");
                form.Render(new[] {
                    new TransferItem { Path="/Studio/Premiere/Trailer.mov", Size=5120*mib, Done=3180*mib, Rate=16*mib, Active=true, Priority=1 },
                    new TransferItem { Path="/Studio/Premiere/Assets.zip", Size=2350*mib, Done=820*mib, Held=true },
                    new TransferItem { Path="/Studio/Premiere/Intro.mp4", Size=248*mib }
                }, 3510*mib, 820*mib, new WorkspaceView(null, false));
                LanguageTests.Capture(form, output, "transfers");
            }
        }
    }
}
