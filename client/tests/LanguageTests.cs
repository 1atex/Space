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
            const string host = "drive.example.org:8443";
            string server = "https://" + host + "/space/";
            Check(DesktopApp.Target(host,server,true)==server+"?lang=en&desktop=1#files","desktop default");
            Check(DesktopApp.Target(host,server+"?lang=en#files/Studio%20A",false)==server+"?lang=ru&desktop=1#files/Studio%20A","desktop deep link");
            foreach(string address in new[]{ "https://drive.example.org/space/", "http://"+host+"/space/",
                server+"?token=secret", server+"../", "https://user@"+host+"/space/", server+"\n#files" })
            {
                bool blocked = false;
                try { DesktopApp.Target(host,address,true); }
                catch (InvalidDataException) { blocked = true; }
                Check(blocked,"desktop rejects unrelated address");
            }
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string output = args.Length == 0 ? null : args[0];
            Check(Path.GetFileName(Program.Exe)=="Space.exe","compatible update image name");
            Check(Path.GetFileName(Program.ShortcutPath(root))=="Veldisk.lnk","new shortcut name");
            var legacy=Path.Combine(root,"Space.lnk");
            File.WriteAllText(legacy,"existing link");
            Check(Program.ShortcutPath(root)==legacy,"avoid duplicate shortcut");
            File.Delete(legacy);
            var ru = CultureInfo.GetCultureInfo("ru-RU");
            var en = CultureInfo.GetCultureInfo("en-US");
            Check(!Lang.UseEnglish(null, ru) && Lang.UseEnglish(null, en), "system language");
            Check(Lang.UseEnglish("en", ru) && !Lang.UseEnglish("ru", en), "explicit preference");
            Check(!Lang.UseEnglish("invalid", ru), "invalid preference");
            var account = new Profile { drive = "X", username = "alex", server = "drive.example.org",
                capacityBytes = 120L << 30, folders = new[] {
                    new FolderQuota { id = "shared-id", name = "Studio", role = "write" },
                    new FolderQuota { id = "view-id", name = "physical", workspaceId = "ws", workspaceName = "Films", kind = "ready" }
                }
            };
            foreach (bool english in new[] { false, true })
            {
                Check(Lang.Save(root, english), "save");
                Lang.Load(root);
                Check(Lang.English == english, "reload");
                var portal = "https://drive.example.org/space/" + Lang.WebQuery + "#";
                Check(Dashboard.PortalUrl(account, "files") == portal + "files", "open app at drive");
                Check(Dashboard.PortalUrl(account, "send-file", "/Studio/Scene #1?.mov") ==
                    portal + "send-file/Studio%2FScene%20%231%3F.mov", "escape file routes");
                Check(Lang.WebQuery == (english ? "?lang=en" : "?lang=ru"), "browser language hint");
                Lang.BeginMount();
                var view = new WorkspaceView(account.folders, false);
                var visible = english ? "/Films/Ready" : "/Films/Готовое";
                Check(view.Show("/physical") == visible && view.Resolve(visible) == "/physical", "workspace translation");
                using (var login = new Welcome(account, false, false, true))
                {
                    Capture(login, output, "welcome");
                    Check(login.Controls.OfType<LinkLabel>().Single(c => c.Text == GuestSession.Caption).Visible, "session link");
                    int height = login.Height;
                    IButtonControl toggle = login.Controls.OfType<LinkLabel>().Single(c => c.Text == Lang.T("Войти по логину и паролю", "Use username and password"));
                    toggle.PerformClick();
                    Capture(login, output, "password");
                    Check(login.Height > height && login.Controls.OfType<TextBox>().Count(c => c.Visible) == 3, "password fields");
                    toggle.PerformClick();
                    Check(login.Height == height, "restore browser layout");
                }
                string opened = null;
                using (var guest = new GuestSession("https://Drive.Example.org:443/space/?user=alex#secret", link => {
                    opened = link;
                    return true;
                }))
                {
                    Capture(guest, output, "guest");
                    var input = guest.Controls.OfType<TextBox>().Single();
                    Check(input.Text == "drive.example.org", "only display the guest destination");
                    foreach (var invalid in new[] { "", "http://drive.example.org", "https://alex:pw@drive.example.org/space/",
                        "file:///C:/Windows", "https://example.org\\share", "https://example.org/other", "--install" })
                    {
                        input.Text = invalid;
                        guest.AcceptButton.PerformClick();
                        Check(opened == null && guest.Visible, "invalid guest address");
                    }
                    input.Text = "https://Drive.Example.org:8443/space/invite#secret";
                    guest.AcceptButton.PerformClick();
                    Check(opened == "https://drive.example.org:8443/space/" + Lang.WebQuery, "no guest credentials in URL");
                    Check(guest.DialogResult == DialogResult.OK, "guest exit");
                }
                using (var guest = new GuestSession("drive.example.org", link => false))
                {
                    Capture(guest, null, "guest");
                    guest.AcceptButton.PerformClick();
                    Check(guest.Visible, "failed browser launch permits retry");
                }
                using (var ready = new ReadyRecipients("Studio", new[] { "nina", "sam", "mike" }))
                {
                    ready.Controls.OfType<ListBox>().Single().SetSelected(0, true);
                    Capture(ready, output, "ready");
                    Check(ready.Selected.Single() == "nina", "recipient");
                }
                using (var ready = new ReadyRecipients("Studio / Summer", Enumerable.Range(1, 40).Select(i => "member-" + i).ToArray()))
                {
                    Capture(ready, null, "ready-group");
                    var toggle = ready.Controls.OfType<Button>().Single(c => c.DialogResult == DialogResult.None);
                    var send = ready.Controls.OfType<Button>().Single(c => c.DialogResult == DialogResult.OK);
                    Check(!send.Enabled, "no recipients");
                    toggle.PerformClick();
                    Check(ready.Selected.Length == 40 && send.Enabled, "select all");
                    Capture(ready, output, "ready-group");
                    toggle.PerformClick();
                    Check(ready.Selected.Length == 0 && !send.Enabled, "clear all");
                    ready.Controls.OfType<ListBox>().Single().SetSelected(39, true);
                    send.PerformClick();
                    Check(ready.DialogResult == DialogResult.OK && ready.Selected.Single() == "member-40", "preserve selection on close");
                }
                using (var invite = new FolderChooser(account.folders, view, null, null))
                {
                    Capture(invite, output, "invite");
                    var list = invite.Controls.OfType<ListBox>().Single();
                    Check(list.SelectedIndex == 0, "default invite folder");
                    list.SelectedIndex = 1;
                    invite.AcceptButton.PerformClick();
                    Check(invite.Chosen == "/physical", "invite resolves actual folder");
                }
                string changed = null;
                using (var folders = new FolderChooser(account.folders, view, path => path == "/Studio",
                    (path, muted) => changed = path + (muted ? "-" : "+")))
                {
                    Capture(folders, output, "folder-alerts");
                    var list = folders.Controls.OfType<ListBox>().Single();
                    Check(!list.GetSelected(0) && list.GetSelected(1), "initial alert selections");
                    list.SetSelected(0, true);
                    folders.AcceptButton.PerformClick();
                    Check(changed == "/Studio+", "only selected folder toggled");
                }
                int backupsOpened = 0;
                Action openBackups = () => backupsOpened++;
                using (var member = new MigrationPanel(account,false,null,null,null,null,openBackups,null,null))
                {
                    Capture(member, output, "migration-member");
                    Check(!member.Controls.OfType<LinkLabel>().Any(c => c.Text == MigrationPanel.BackupTitle),
                        "server backups must be hidden for members");
                    Check(!member.Controls.OfType<Button>().Any(c => c.Visible && c.Text == Lang.T("Перенос команды", "Transfer team")),
                        "team transfer must be hidden for members");
                }
                using (var migration = new MigrationPanel(account,true,null,null,null,null,openBackups,null,null))
                {
                    Capture(migration, output, "migration");
                    IButtonControl backups = migration.Controls.OfType<LinkLabel>().Single(c => c.Text == MigrationPanel.BackupTitle);
                    backups.PerformClick();
                    Check(backupsOpened == 1, "server backups action");
                    migration.SamplePreview(output);
                    string folder;
                    Check(MigrationRequest.Resolve(account,view,@"X:\Studio\Design",true,out folder)=="/Studio/Design" &&
                           folder=="shared-id","transfer resolves a mounted folder");
                    Check(MigrationRequest.Resolve(account,view,"X:"+visible.Replace('/','\\'),false,out folder)=="/physical" &&
                           folder=="view-id","transfer resolves a workspace");
                    bool refused = false;
                    try { MigrationRequest.Resolve(account,view,@"X:\Films",false,out folder); }
                    catch (UnauthorizedAccessException) { refused=true; }
                    Check(refused,"transfer refuses a virtual workspace");
                    refused=false;
                    try { MigrationRequest.Resolve(account,view,"X:"+visible.Replace('/','\\'),true,out folder); }
                    catch (UnauthorizedAccessException) { refused=true; }
                    Check(refused,"transfer refuses a read-only destination");
                    refused=false;
                    try { MigrationRequest.LocalPath(@"X:\Studio","X",false); }
                    catch (IOException) { refused=true; }
                    Check(refused,"transfer refuses the Space drive as a local path");
                    refused=false;
                    try { MigrationRequest.LocalPath(Program.Root,"X",false); }
                    catch (IOException) { refused=true; }
                    Check(refused,"transfer refuses app data");
                    string marker=Path.Combine(root,"migration.fixture");
                    var options=new MigrationRequest { Remote="/Studio", FolderId="shared-id", Local=@"C:\Demo", Mode=1, Conflict=1 };
                    options.Save(marker);
                    options.Save(marker);
                    var saved=MigrationRequest.Read(marker);
                    Check(saved.FolderId=="shared-id" && !saved.Import && saved.Local==options.Local && saved.Conflict==1,
                        "protected resumable selection");
                    File.Delete(marker);
                }
                using (var settings = new TransferSettings())
                {
                    Capture(settings, output, "speed");
                    var schedule = settings.Controls.OfType<CheckBox>().Single();
                    var time = settings.Controls.OfType<Panel>().SelectMany(c => c.Controls.OfType<ComboBox>()).ToArray();
                    Check(time.Length == 4 && time.All(c => !c.Enabled), "schedule disabled");
                    schedule.Checked = true;
                    Check(time.All(c => c.Enabled) && time.Select(c => c.SelectedIndex).SequenceEqual(new[] {9, 0, 18, 0}), "schedule defaults");
                    time[0].SelectedIndex = 23;
                    time[1].SelectedIndex = 45;
                    time[2].SelectedIndex = 6;
                    time[3].SelectedIndex = 30;
                    Capture(settings, output, "schedule");
                }
                using (var profiles = new ServerChooser(Path.Combine(root, "fixture"), new[] {
                    account, new Profile { server="studio.example.org", username="sam", drive="Y" },
                    new Profile { server="drive.example.org", username="nina", drive="Z" }
                }.ToList())) Capture(profiles, output, "profiles");
                using (var disk = new DiskSearch(account, view, delegate {}))
                {
                    disk.Controls.OfType<TextBox>().Single().Text = "Trailer";
                    disk.AddPage(new DiskSearch.Reply { items = new[] {
                        new DiskSearch.Hit { path="/Studio/Trailer", dir=true },
                        new DiskSearch.Hit { path="/Studio/Premiere/Trailer.mov", size=5379111241L },
                        new DiskSearch.Hit { path="/Studio/Trailer/Trailer.mp4", size=8724152L },
                        new DiskSearch.Hit { path="/Studio/Archive/Trailer.psd", size=175112192L }
                    } });
                    Capture(disk, output, "search");
                    Check(disk.Controls.OfType<ListBox>().Single().Items.Count == 4, "search results");
                }
                using (var inbox = new NotificationCenter())
                {
                    var events = new[] {
                        Lang.T("Папка готова", "Folder ready"), Lang.T("sam загрузил файл для вас", "sam uploaded a file for you"),
                        Lang.T("Вам открыт доступ", "You were granted access"), Lang.T("nina обновила файл", "nina updated a file"),
                        Lang.T("Скачали файл Space Drop", "Space Drop file downloaded"), Lang.T("sam создал папку", "sam created a folder")
                    };
                    var details = new[] {"Studio / Premiere", "Studio / Trailer.mov", "Studio", "Studio / Storyboard.pdf", "Trailer.zip", "Studio / Scenes"};
                    inbox.Render(new NoticePage { unread=3, seen=3, more=true, items=events.Select((title,i) =>
                        new Notice { id=6-i,title=title,detail=details[i],at=DateTimeOffset.UtcNow.AddMinutes(-11*i).ToUnixTimeMilliseconds() }
                    ).ToArray() }, false);
                    Capture(inbox, output, "notifications-content");
                }
                using (var notices = new NoticeOptions(128))
                {
                    Capture(notices, output, "alerts");
                    var all=notices.Controls.OfType<Button>().Single(b=>b.Text==Lang.T("Отключить все","Turn all off"));
                    all.PerformClick();
                    Check(notices.Mask==255 && all.Text==Lang.T("Включить все","Turn all on"),"Disable alerts");
                    all.PerformClick();
                    Check(notices.Mask==0,"Enable alerts");
                }
                using (var panel = new DrivePanel(account))
                {
                    var items = new[] {
                        new ActivityEntry { Path="/Studio/Trailer.mov", User="sam", Action="upload", Done=35, Total=100 },
                        new ActivityEntry { Path="/Studio/Storyboard.pdf", User="nina", Action="replace" },
                        new ActivityEntry { Path="/Studio/Scenes", User="mike", Action="mkdir" }
                    };
                    for (int i = 0; i < items.Length; i++)
                        items[i].At = DateTimeOffset.UtcNow.AddMinutes(-11 * i).ToUnixTimeMilliseconds();
                    panel.Render(true, false, false, 0, Lang.T("Подключено", "Connected"),
                        -1, false, "", null, new[] { "alex" }, view, null);
                    Capture(panel, output, "panel-empty");
                    Check(panel.OpenApp.Enabled && panel.OpenApp.Text == Lang.T("Открыть приложение", "Open app"),
                        "open app button");
                    Check(panel.Explorer.Right < panel.OpenApp.Left && panel.OpenApp.Right < panel.ClientSize.Width,
                        "drive actions overlap");
                    int compact = panel.Height;
                    panel.Render(true, false, false, 36L << 30, Lang.T("Подключено", "Connected"),
                        -1, false, "", items, new[] { "sam", "nina" }, view, null);
                    Check(panel.Height > compact, "activity should expand the panel");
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

    internal sealed partial class MigrationPanel
    {
        internal void SamplePreview(string output)
        {
            mode.SelectedIndex=1;
            source.Text=@"X:\Studio\Summer";
            destination.Text=@"C:\Projects\Summer";
            ResetPlan();
            ShowPreview(new PortablePlan { Files=428, Folders=12, CanRun=true, Bytes=9L<<30, AvailableBytes=82L<<30,
                Warnings=new string[0], Remote="/Studio/Summer" },new MigrationRequest{Mode=1, FolderId="shared-id"});
            LanguageTests.Capture(this, output, "migration-preview");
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
