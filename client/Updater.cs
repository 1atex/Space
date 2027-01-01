using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    internal static partial class Updater
    {
        private static readonly string Folder = Path.Combine(Program.Root, "updates");
        private static readonly string Candidate = Path.Combine(Folder, "candidate.exe");
        private static readonly string Manifest = Path.Combine(Folder, "offer.json");
        private static readonly string Helper = Path.Combine(Folder, "helper.exe");
        private static readonly string RestoreHelper = Path.Combine(Folder, "restore.exe");
        private static readonly string Backup = Path.Combine(Folder, "previous.exe");
        private static readonly string Journal = Path.Combine(Folder, "transaction.bin");
        private static readonly string Rejected = Path.Combine(Folder, "rejected.txt");
        private static readonly string Confirmed = Path.Combine(Folder, "mounted.txt");
        private static readonly string Requested = Path.Combine(Folder, "rollback.txt");
        private static readonly byte[] Purpose = Utf8Bytes("SpaceDrive/update-state/v1");
        private static volatile string trialId;
        private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(120);
        private const string ApplyFlag = "--space-apply";
        private const string RestoreFlag = "--space-restore";
        private const string TrialFlag = "--space-trial";

        private static byte[] Utf8Bytes(string value) { return System.Text.Encoding.UTF8.GetBytes(value); }
        private sealed class Transaction
        {
            public string Id { get; set; }
            public string OldHash { get; set; }
            public string OldVersion { get; set; }
            public string Offer { get; set; }
        }

        public static bool Trial { get { return trialId != null; } }
        public static bool RollbackRequested { get { return Matches(Requested, trialId); } }

        private static bool Same(string a, string b)
        {
            return String.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }

        private static void Regular(string path)
        {
            if ((File.Exists(path) || Directory.Exists(path)) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(Lang.T("Символьные ссылки в каталоге обновлений не поддерживаются.", "Symbolic links in the updates folder are unsupported."));
        }

        private static void Prepare()
        {
            if (!Same(Program.Exe, Path.Combine(Program.Root, "Space.exe"))) throw new InvalidOperationException();
            Regular(Program.Root);
            Regular(Folder);
            Regular(Program.Exe);
            Directory.CreateDirectory(Folder);
        }

        private static FileStream Acquire()
        {
            Prepare();
            string path = Path.Combine(Folder, "lock");
            Regular(path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private static byte[] Read(string path, int max)
        {
            Regular(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length <= 0 || stream.Length > max) throw new InvalidDataException(Lang.T("Неверный размер файла обновления.", "Invalid update file size."));
                return ReadExact(stream, (int)stream.Length);
            }
        }

        private static string ReadText(string path) { return Utf8.GetString(Read(path, ManifestLimit)); }

        // Every replacement stays on the installation volume, including a rollback.
        // The random file is ours only when FileMode.CreateNew actually succeeded.
        private static void Atomic(string dest, byte[] bytes)
        {
            Regular(dest);
            string temp = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (File.Exists(dest)) File.Replace(temp, dest, null);
                else File.Move(temp, dest);
                created = false;
            }
            finally { if (created) Remove(temp); }
        }

        private static void Remove(string path)
        {
            try { Regular(path); File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static bool Matches(string path, string id)
        {
            if (id == null || !File.Exists(path)) return false;
            try { return ReadText(path) == id; }
            catch (IOException) { return false; }
        }

        private static void WriteJournal(Transaction record)
        {
            string json = new JavaScriptSerializer().Serialize(record);
            Atomic(Journal, ProtectedData.Protect(Utf8.GetBytes(json), Purpose, DataProtectionScope.CurrentUser));
        }

        private static Transaction Load(out Release release)
        {
            var bytes = ProtectedData.Unprotect(Read(Journal, 65536), Purpose, DataProtectionScope.CurrentUser);
            var record = new JavaScriptSerializer().Deserialize<Transaction>(Utf8.GetString(bytes));
            Guid id;
            if (record == null || !Guid.TryParseExact(record.Id, "N", out id) || !ValidHash(record.OldHash))
                throw new InvalidDataException(Lang.T("Ошибка журнала обновления.", "Update journal error."));
            release = VerifyOffer(record.Offer);
            if (ParseVersion(record.OldVersion) >= release.Number) throw new InvalidDataException(Lang.T("Ошибка порядка версий.", "Invalid version order."));
            return record;
        }

        private static void ClearTransaction()
        {
            File.Delete(Journal);
            Remove(Confirmed);
            Remove(Requested);
            Remove(Backup);
            Remove(Manifest);
            Remove(Candidate);
            Remove(Helper);
            Remove(RestoreHelper);
        }

        private static Process Launch(string exe, string expected, string arguments)
        {
            // Keep the exact verified file open without write or delete sharing through CreateProcess.
            Regular(exe);
            using (var file = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length <= 0 || file.Length > ImageLimit || Hash(ReadExact(file, (int)file.Length)) != expected)
                    throw new InvalidDataException(Lang.T("Файл приложения изменился перед запуском.", "The app file changed before launch."));
                var process = Process.Start(new ProcessStartInfo(exe, arguments) {
                    WorkingDirectory = Program.Root, UseShellExecute = false,
                    CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                });
                if (process == null) throw new IOException(Lang.T("Не удалось запустить Veldisk.", "Could not start Veldisk."));
                return process;
            }
        }

        private static void StartHelper(bool restore, string id, byte[] image, string digest)
        {
            string path = restore ? RestoreHelper : Helper;
            Atomic(path, image);
            using (var self = Process.GetCurrentProcess())
            {
                string args = (restore ? RestoreFlag : ApplyFlag) + " " + id + " " +
                    self.Id.ToString(Numeric) + " " + self.StartTime.ToUniversalTime().Ticks.ToString(Numeric);
                using (Launch(path, digest, args)) { }
            }
        }

        // Called only after the UI has checked that the mount can be closed cleanly.
        public static void Apply()
        {
            using (Acquire())
            {
                if (Trial || File.Exists(Journal)) throw new IOException(Lang.T("Обновление уже выполняется.", "Update already in progress."));
                var release = VerifyOffer(ReadText(Manifest));
                if (!Eligible(release)) throw new InvalidDataException(Lang.T("Версия не новее установленной.", "Version is no newer than the installed one."));
                byte[] candidate = Read(Candidate, ImageLimit);
                if (candidate.Length != release.Size) throw new InvalidDataException(Lang.T("Размер обновления изменился.", "Update size changed."));
                VerifyImage(candidate, release.Hash, release.Number);
                byte[] old = Read(Program.Exe, ImageLimit);
                string hash = Hash(old);
                if (Hash(Read(Own.Location, ImageLimit)) != hash)
                    throw new IOException(Lang.T("Установленная копия Veldisk отличается от запущенной. Откройте Veldisk из меню «Пуск».", "The installed Veldisk app differs from the running copy. Open Veldisk from Start."));
                VerifyImage(old, hash, Own.GetName().Version);
                var state = new Transaction {
                    Id = Guid.NewGuid().ToString("N"), Offer = release.Text,
                    OldHash = hash, OldVersion = Own.GetName().Version.ToString(3)
                };
                Atomic(Backup, old);
                Remove(Requested);
                Remove(Confirmed);
                WriteJournal(state);
                // The known-good client must supervise. A release that cannot even
                // start its CLR must not also be responsible for rolling itself back.
                try { StartHelper(false, state.Id, old, hash); }
                catch { File.Delete(Journal); throw; }
            }
        }

        private static bool WaitForParent(string pid, string ticks)
        {
            int id;
            long created;
            if (!Int32.TryParse(pid, out id) || id <= 0 || !Int64.TryParse(ticks, out created)) return false;
            Process parent;
            try { parent = Process.GetProcessById(id); }
            catch (ArgumentException) { return true; }
            using (parent)
            {
                try
                {
                    if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != created) return true;
                    return parent.WaitForExit(90000);
                }
                catch (InvalidOperationException) { return true; }
            }
        }

        private static void Install(string expected, byte[] image)
        {
            // Some antivirus scanners briefly retain the image after process exit.
            for (int attempt = 0; ; ++attempt)
            {
                if (Hash(Read(Program.Exe, ImageLimit)) != expected)
                    throw new InvalidDataException(Lang.T("Установленная версия изменилась во время обновления.", "The installed version changed during the update."));
                try { Atomic(Program.Exe, image); return; }
                catch (IOException) { if (attempt >= 20) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= 20) throw; }
                Thread.Sleep(150);
            }
        }

        private static byte[] VerifiedBackup(Transaction record)
        {
            byte[] old = Read(Backup, ImageLimit);
            VerifyImage(old, record.OldHash, ParseVersion(record.OldVersion));
            return old;
        }

        private static void Rollback(Transaction record, Release release)
        {
            Atomic(Rejected, Utf8.GetBytes(release.Version));
            Install(release.Hash, VerifiedBackup(record));
            ClearTransaction();
            using (Launch(Program.Exe, record.OldHash, "--tray")) { }
        }

        private static void Supervise(Transaction record, Release release)
        {
            Process trial;
            try { trial = Launch(Program.Exe, release.Hash, "--tray " + TrialFlag + " " + record.Id); }
            catch { Rollback(record, release); return; }
            using (trial)
            {
                Stopwatch elapsed = Stopwatch.StartNew();
                while (!trial.WaitForExit(250) && !Matches(Confirmed, record.Id))
                {
                    if (elapsed.Elapsed < HealthTimeout) continue;
                    Atomic(Requested, Utf8.GetBytes(record.Id));
                    // A mounted instance must unmount itself. Leave the journal for the
                    // next launch if the UI cannot exit safely, never terminate it forcibly.
                    if (!trial.WaitForExit(30000) && !Matches(Confirmed, record.Id)) return;
                    break;
                }
            }
            if (Matches(Confirmed, record.Id)) ClearTransaction();
            else Rollback(record, release);
        }

        private static void RunHelper(string[] args, bool restore)
        {
            if (args.Length != 4 || !Same(Own.Location, restore ? RestoreHelper : Helper)) return;
            if (!WaitForParent(args[2], args[3])) return;
            using (Acquire())
            {
                Release release;
                Transaction record = Load(out release);
                if (args[1] != record.Id) return;
                byte[] self = Read(Own.Location, ImageLimit);
                VerifyImage(self, record.OldHash, ParseVersion(record.OldVersion));
                if (restore)
                {
                    Rollback(record, release);
                    return;
                }
                try
                {
                    var candidate = Read(Candidate, ImageLimit);
                    if (candidate.Length != release.Size) throw new InvalidDataException();
                    VerifyImage(candidate, release.Hash, release.Number);
                    VerifiedBackup(record);
                    Install(record.OldHash, candidate);
                }
                catch
                {
                    if (Hash(Read(Program.Exe, ImageLimit)) != record.OldHash) throw;
                    Atomic(Rejected, Utf8.GetBytes(release.Version));
                    ClearTransaction();
                    using (Launch(Program.Exe, record.OldHash, "--tray")) { }
                    return;
                }
                Supervise(record, release);
            }
        }

        // Run before the panel mutex. Helpers never open a UI or use a supplied file path.
        public static bool HandleArgs(string[] args)
        {
            if (args.Length == 0) return false;
            if (args[0] == ApplyFlag || args[0] == RestoreFlag)
            {
                try { RunHelper(args, args[0] == RestoreFlag); }
                catch (Exception ex)
                {
                    // The next normal start can recover even if the helper itself crashed.
                    try { Atomic(Path.Combine(Folder, "error.txt"), Utf8.GetBytes(ex.GetType().Name)); }
                    catch { }
                }
                return true;
            }
            if (args.Length == 3 && args[0] == "--tray" && args[1] == TrialFlag)
            {
                try
                {
                    Release release;
                    var record = Load(out release);
                    if (args[2] != record.Id || !Same(Own.Location, Program.Exe) ||
                        Hash(Read(Program.Exe, ImageLimit)) != release.Hash) return true;
                    trialId = record.Id;
                }
                catch { return true; }
            }
            return false;
        }

        // Called after the panel mutex has been acquired, before copying any installer.
        public static bool Recover()
        {
            if (Trial) return false;
            if (!File.Exists(Journal))
            {
                if (Directory.Exists(Folder))
                {
                    try { using (Acquire()) { Remove(Helper); Remove(RestoreHelper); } }
                    catch (IOException) { }
                }
                return false;
            }
            FileStream guard;
            try { guard = Acquire(); }
            catch (IOException) { return true; }
            using (guard)
            {
                if (!File.Exists(Journal)) return false;
                Release release;
                Transaction record = Load(out release);
                string actual = Hash(Read(Program.Exe, ImageLimit));
                if (actual == record.OldHash)
                {
                    Atomic(Rejected, Utf8.GetBytes(release.Version));
                    ClearTransaction();
                    return false;
                }
                if (actual != release.Hash) throw new IOException(Lang.T("Файл Veldisk изменён. Автоматический откат остановлен.", "Veldisk was modified. Automatic rollback stopped."));
                if (Matches(Confirmed, record.Id))
                {
                    ClearTransaction();
                    return false;
                }
                StartHelper(true, record.Id, VerifiedBackup(record), record.OldHash);
                return true;
            }
        }

        public static void Healthy()
        {
            string id = trialId;
            if (id == null || RollbackRequested) return;
            Atomic(Confirmed, Utf8.GetBytes(id));
            trialId = null;
        }
    }
}
