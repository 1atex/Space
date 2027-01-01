using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;

namespace SpaceDrive
{
    // A restart restores a suggestion for review. It never schedules a write.
    internal sealed class MigrationRequest
    {
        public int Mode { get; set; }
        public int Conflict { get; set; }
        public string FolderId { get; set; }
        public string Remote { get; set; }
        public string Local { get; set; }
        internal bool Import { get { return Mode == 0; } }
        internal bool Zip { get { return Mode == 2; } }

        internal static string Resolve(Profile profile, WorkspaceView view, string path, bool write, out string id)
        {
            var volume = profile.drive + @":\";
            var full = Path.GetFullPath(path).TrimEnd('\\');
            if (volume.Length != 3 || !full.StartsWith(volume, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Lang.T("Выберите общую папку на диске Veldisk.", "Choose a shared folder on the Veldisk drive."));
            string remote = view.Resolve(full.Substring(2).Replace('\\', '/'));
            var root = remote.Split('/')[1];
            var grant = (profile.folders ?? new FolderQuota[0]).FirstOrDefault(f =>
                String.Equals(f.name, root, StringComparison.OrdinalIgnoreCase));
            if (WorkspaceView.Virtual(remote) || grant == null || String.IsNullOrEmpty(grant.id) || write && grant.role != "write")
                throw new UnauthorizedAccessException(Lang.T("Проверьте доступ к выбранной папке Veldisk.", "Check your access to this Veldisk folder."));
            id = grant.id;
            return "/" + grant.name + remote.Substring(root.Length + 1);
        }

        internal static string LocalPath(string path, string drive, bool zip)
        {
            var full = Path.GetFullPath(path);
            if (full.Length < 3 || full[1] != ':' || full[2] != '\\' ||
                full.StartsWith(drive + ":", StringComparison.OrdinalIgnoreCase))
                throw new IOException(Lang.T("Выберите папку на другом локальном диске.", "Choose a folder on another local drive."));
            if (zip && !String.Equals(Path.GetExtension(full), ".zip", StringComparison.OrdinalIgnoreCase))
                throw new IOException(Lang.T("Нужен файл с расширением .zip.", "Select a file ending in .zip."));
            string folder = (zip ? Path.GetDirectoryName(full) : full).TrimEnd('\\') + "\\";
            string app = Program.Root.TrimEnd('\\') + "\\";
            if (folder.StartsWith(app, StringComparison.OrdinalIgnoreCase) || !zip && app.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Lang.T("Выберите папку без служебных данных Veldisk.", "Choose a folder outside the Veldisk app data tree."));
            return full;
        }

        static readonly byte[] Purpose = Encoding.UTF8.GetBytes("SpaceDrive/transfer-selection/v1");
        internal void Save(string file)
        {
            var bytes = Encoding.UTF8.GetBytes(Program.Json.Serialize(this));
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                File.WriteAllBytes(temp, ProtectedData.Protect(bytes, Purpose, DataProtectionScope.CurrentUser));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static MigrationRequest Read(string file)
        {
            if (!File.Exists(file)) return null;
            if (new FileInfo(file).Length > 1 << 20) throw new InvalidDataException();
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(file), Purpose, DataProtectionScope.CurrentUser);
            var saved = Program.Json.Deserialize<MigrationRequest>(Encoding.UTF8.GetString(bytes));
            if (saved == null || saved.Mode < 0 || saved.Mode > 2 || saved.Conflict < 0 || saved.Conflict > 2 ||
                String.IsNullOrEmpty(saved.FolderId) || String.IsNullOrEmpty(saved.Local) ||
                String.IsNullOrEmpty(saved.Remote) || !saved.Remote.StartsWith("/", StringComparison.Ordinal))
                throw new InvalidDataException();
            return saved;
        }
    }

    internal sealed partial class Dashboard
    {
        MigrationPanel migration;
        bool MovingFiles { get { return migration != null && migration.Busy; } }
        string MigrationSummary()
        {
            return MovingFiles ? migration.Status : Lang.T("Перенос", "Transfer files");
        }

        void ShowServerBackups()
        {
            if (p.owner && !exiting) Go("backups");
        }

        void ShowMigration()
        {
            if (editing || exiting || starting) return;
            if (host == null || fs == null || storage == null) { ShowPanel(); return; }
            WakeEco();
            if (migration == null || migration.IsDisposed)
            {
                var form = migration = new MigrationPanel(p, p.owner, storage, fs, delegate {
                    if (editing || exiting) return;
                    editing = true;
                    try { TransferProfiles(); }
                    finally { editing = false; }
                },
                    delegate { if (p.owner) Go("team-transfer"); },
                    ShowServerBackups,
                    delegate { if (feed != null) feed.RefreshNow(); },
                    delegate(string text) { if (!exiting) Note(MigrationPanel.Title, text); });
                form.FormClosed += delegate { if (migration == form) migration = null; };
            }
            migration.Show();
            migration.WindowState = System.Windows.Forms.FormWindowState.Normal;
            migration.Activate();
        }
    }
}
