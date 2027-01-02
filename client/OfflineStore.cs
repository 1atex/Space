using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SpaceDrive
{
    // One instance per profile. No remote path is ever used as a local filename.
    // The index is the commit point. New blobs stay invisible until all directories
    // of a pin have been scanned and the complete replacement index is durable.
    internal sealed partial class OfflineStore : IDisposable
    {
        private const long GiB = 1L << 30, Reserve = 512L << 20;
        private const int MaxIndex = 16 << 20, MaxNodes = 50000;
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private readonly object gate = new object();
        private readonly Dav dav;
        internal Dav Source { get { return dav; } }
        private string root, index;
        private DriveInfo volume;
        private readonly Dictionary<string, Item> files = new Dictionary<string, Item>(Names);
        private readonly Dictionary<string, List<Item>> children = new Dictionary<string, List<Item>>(Names);
        private readonly Dictionary<string, string> errors = new Dictionary<string, string>(Names);
        private Dictionary<string, FolderQuota> allowed;
        private volatile State state = new State();
        private readonly HashSet<string> pinRoots = new HashSet<string>(Names);
        private long used, staging, inFlight, received;
        private bool disposed, online, busy, pending, owner;
        private readonly HashSet<string> pendingPins = new HashSet<string>(Names);
        private bool pendingAll;
        private int epoch;
        private string current, progress = "", warning = "";

        internal volatile Func<Entry,string,Action<long,long>,bool> TryDownload = null;
        private long serverPinned;
        internal long ServerPinned { get { return Interlocked.Read(ref serverPinned); } }

        private sealed class State
        {
            public int Version = 1, Limit = 5;
            public bool Owner, Saver;
            public Dictionary<string,bool> Modes = new Dictionary<string,bool>(Names);
            public List<PinCopy> Copies = new List<PinCopy>();
        }

        private sealed class PinCopy
        {
            public string Path;
            public FolderQuota Folder;
            public long Time;
            public List<Item> Items = new List<Item>();
        }

        private sealed class Item
        {
            public string Path, ETag, Blob;
            public long Size, Modified;
            public bool IsDir;
            public Entry Info()
            {
                return new Entry { Path = Path, ETag = ETag, Size = Size, IsDir = IsDir,
                    Modified = new DateTime(Modified, DateTimeKind.Utc) };
            }
            public bool Matches(Entry e)
            {
                return Path == e.Path && IsDir == e.IsDir && (IsDir || Size == e.Size) && ETag == e.ETag &&
                    Modified == e.Modified.Ticks;
            }
        }

        public OfflineStore(string accountCacheDir, Dav dav)
        {
            this.dav = dav;
            home = Path.GetFullPath(accountCacheDir).TrimEnd(Path.DirectorySeparatorChar) + ".offline";
            InitLocation();
            if (unavailable) { Rebuild(); return; }
            if (!Directory.Exists(root)) { Rebuild(); return; }
            EnsureRoot();
            LoadPages();
            bool managed = File.Exists(index);
            if (managed)
            {
                try
                {
                    if (new FileInfo(index).Length > MaxIndex || !Regular(index))
                        throw new InvalidDataException();
                    var loaded = Serializer().Deserialize<State>(File.ReadAllText(index));
                    Validate(loaded);
                    state = loaded;
                    Rebuild();
                }
                catch (Exception)
                {
                    state = new State();
                    Rebuild();
                    warning = Lang.T("Кеш повреждён. Закрепите папки заново.", "Cache damaged. Pin the folders again.");
                }
            }
            owner = state.Owner;
            LoadParts();
            if (!managed) return;
            // Only garbage-collect generated names in this account's private cache.
            var live = new HashSet<string>(files.Values.Where(f => !f.IsDir).Select(f => f.Blob), Names);
            foreach (string file in Directory.EnumerateFiles(root))
            {
                string name = Path.GetFileName(file);
                if (name.StartsWith("blob-", StringComparison.Ordinal) && name.EndsWith(".bin", StringComparison.Ordinal)
                    && name.Length == 41 && IsId(name.Substring(5, 32)) && !live.Contains(name.Substring(5, 32)))
                    Remove(file);
                if (name.StartsWith(".space-", StringComparison.Ordinal) && name.EndsWith(".part", StringComparison.Ordinal)
                    && name.Length == 44 && IsId(name.Substring(7, 32))) Remove(file);
                if (name.StartsWith("index.json.", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal)
                    && name.Length == 47 && IsId(name.Substring(11, 32))) Remove(file);
            }
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxIndex, RecursionLimit = 12 };
        }

        private void EnsureRoot()
        {
            if (unavailable) throw new IOException(Lang.T("Подключите диск кеша и перезапустите Veldisk.", "Connect the cache drive and restart Veldisk."));
            if (!Names.Equals(root,home)) CheckLocation(root);
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(Lang.T("Недопустимый каталог кеша Veldisk.", "Invalid Veldisk cache folder."));
        }

        private static bool Regular(string path)
        {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }

        private static bool IsId(string id)
        {
            Guid value;
            return Guid.TryParseExact(id, "N", out value);
        }

        private string Blob(string id)
        {
            if (!IsId(id)) throw new InvalidDataException();
            return Path.Combine(root, "blob-" + id + ".bin");
        }

        private static string Top(string path)
        {
            int split = path.IndexOf('/', 1);
            return split < 0 ? path : path.Substring(0, split);
        }

        private static string Parent(string path)
        {
            int split = path.LastIndexOf('/');
            return split < 1 ? "/" : path.Substring(0, split);
        }

        private static bool Below(string path, string folder)
        {
            return Names.Equals(path, folder) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool Valid(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length < 2 || path[0] != '/' || path.Length > 32767) return false;
            foreach (var part in path.Substring(1).Split('/'))
                if (part.Length == 0 || part.Length > 255 || part.TrimEnd(' ', '.') != part ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return true;
        }

        private static FolderQuota ReadOnly(FolderQuota f)
        {
            return new FolderQuota { id = f.id, name = f.name, role = "read", quotaBytes = f.quotaBytes,
                usedBytes = f.usedBytes, workspaceId = f.workspaceId, workspaceName = f.workspaceName,
                kind = f.kind, personalUser = f.personalUser };
        }

        internal static bool SameMount(FolderQuota a, FolderQuota b)
        {
            return a.id == b.id && a.name == b.name && a.workspaceId == b.workspaceId && a.workspaceName == b.workspaceName &&
                a.kind == b.kind && a.personalUser == b.personalUser;
        }

        private void Validate(State s)
        {
            if (s == null || s.Version != 1 || s.Limit < 1 || s.Limit > 1024 || s.Copies == null)
                throw new InvalidDataException();
            var ids = new HashSet<string>(Names);
            if (s.Modes == null || s.Modes.Count > 4096 || s.Modes.Keys.Any(k => k != "/" && !Valid(k)))
                throw new InvalidDataException();
            s.Modes = new Dictionary<string,bool>(s.Modes, Names);
            var roots = new HashSet<string>(Names);
            long remaining = s.Limit * GiB;
            int count = 0;
            foreach (PinCopy pin in s.Copies)
            {
                if (pin == null || !Valid(pin.Path) || pin.Folder == null || Top(pin.Path) != "/" + pin.Folder.name ||
                    pin.Time < 0 || pin.Time > DateTime.MaxValue.Ticks || pin.Items == null ||
                    (pin.Time == 0 && pin.Items.Count != 0) || !roots.Add(pin.Path)) throw new InvalidDataException();
                var dirs = new HashSet<string>(Names) { pin.Path };
                var entries = new HashSet<string>(Names);
                foreach (Item item in pin.Items)
                {
                    if (++count > MaxNodes || item == null || !Valid(item.Path) || !dirs.Contains(Parent(item.Path)) ||
                        !entries.Add(item.Path) || item.Modified < 0 || item.Modified > DateTime.MaxValue.Ticks ||
                        item.Size < 0 || item.Size > remaining) throw new InvalidDataException();
                    if (item.IsDir)
                    {
                        if (item.Blob != null || !dirs.Add(item.Path)) throw new InvalidDataException();
                        continue;
                    }
                    if (!ids.Add(item.Blob)) throw new InvalidDataException();
                    remaining -= item.Size;
                    string path = Blob(item.Blob);
                    if (!Regular(path) || new FileInfo(path).Length != item.Size) throw new InvalidDataException();
                }
            }
            foreach (string path in roots)
                for (string p = Parent(path); p != "/"; p = Parent(p))
                    if (roots.Contains(p)) throw new InvalidDataException();
        }

        private void Add(Item item)
        {
            files.Add(item.Path, item);
            if (item.IsDir) children.Add(item.Path, new List<Item>());
            if (item.Path != "/") children[Parent(item.Path)].Add(item);
            if (!item.IsDir) used += item.Size;
        }

        private void Rebuild()
        {
            used = 0;
            files.Clear();
            children.Clear();
            pinRoots.Clear();
            Add(new Item { Path = "/", IsDir = true });
            foreach (var pin in state.Copies)
            {
                pinRoots.Add(pin.Path);
                if (pin.Time == 0) continue;
                var ancestors = new Stack<string>();
                for (string p = pin.Path; !files.ContainsKey(p); p = Parent(p)) ancestors.Push(p);
                foreach (string p in ancestors) Add(new Item { Path = p, IsDir = true, Modified = pin.Time });
                foreach (Item item in pin.Items) Add(item);
            }
        }

        private static void Remove(string file)
        {
            try { if (File.Exists(file) && Regular(file)) File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void Commit(List<PinCopy> pins, int limit, bool revoke = false, Dictionary<string,bool> modes = null,
                            bool? saver = null)
        {
            if (!revoke) CheckMoving();
            var next = new State { Copies = pins, Limit = limit, Owner = owner, Modes = modes ?? state.Modes,
                                   Saver = saver ?? state.Saver };
            try
            {
                EnsureRoot();
                var bytes = Encoding.UTF8.GetBytes(Serializer().Serialize(next));
                if (bytes.Length > MaxIndex) throw new IOException(Lang.T("Слишком много файлов для закрепления.", "Too many files to pin."));
                string temp = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        file.Write(bytes, 0, bytes.Length);
                        file.Flush(true);
                    }
                    if (File.Exists(index)) File.Replace(temp, index, null);
                    else File.Move(temp, index);
                }
                finally { Remove(temp); }
            }
            catch
            {
                // Refuse stale snapshots even if persisting the revocation failed.
                if (!revoke) throw;
                Remove(index);
                warning = Lang.T("Не удалось сохранить изменения кеша. Проверьте свободное место.", "Could not save cache changes. Check free disk space.");
            }
            var previous = state;
            state = next;
            Rebuild();
            foreach (PinCopy old in previous.Copies)
            {
                if (pins.Contains(old)) continue;
                DropParts(old);
                errors.Remove(old.Path);
                foreach (var item in old.Items)
                {
                    Item replacement;
                    if (!item.IsDir && (!files.TryGetValue(item.Path, out replacement) || replacement.Blob != item.Blob))
                        Remove(Blob(item.Blob));
                }
            }
        }

        public string[] Pins { get { lock (gate) return state.Copies.Select(p => p.Path).ToArray(); } }
        public bool Busy { get { lock (gate) return busy || moving; } }
        public long UsedBytes { get { lock (gate) return used + staging + received + pageBytes + partialBytes; } }
        public int LimitGiB { get { lock (gate) return state.Limit; } }
        public bool Owner { get { lock (gate) return state.Owner; } }
        public DateTime LastSyncUtc
        {
            get { lock (gate) return new DateTime(state.Copies.Select(p => p.Time).DefaultIfEmpty().Max(), DateTimeKind.Utc); }
        }
        public FolderQuota[] Folders
        {
            get
            {
                lock (gate)
                    return state.Copies.Where(p => p.Time != 0).GroupBy(p => p.Folder.name, Names)
                        .Select(g => ReadOnly(g.First().Folder)).ToArray();
            }
        }
        public string Status
        {
            get
            {
                lock (gate)
                {
                    if (warning.Length > 0) return warning;
                    if (moving) return Lang.T("Переносим кеш…", "Moving cache…");
                    if (progress.Length > 0) return progress;
                    if (errors.Count != 0) return errors.Values.First();
                    if (state.Copies.Count == 0) return Lang.T("Нет закреплённых папок", "No pinned folders");
                    if (!online) return Lang.T("Без сети · только чтение", "Offline · read-only");
                    return busy ? Lang.T("Проверяем файлы…", "Checking files…") : Lang.T("Все папки обновлены", "All folders up to date");
                }
            }
        }

        public string PinStatus(string path)
        {
            lock (gate)
            {
                var pin = state.Copies.Find(p => Names.Equals(p.Path, path));
                if (pin == null) return "";
                if (Names.Equals(current, path)) return pin.Time == 0 ? Lang.T("Скачивание", "Downloading") : Lang.T("Обновление", "Updating");
                if (errors.ContainsKey(path)) return Lang.T("Ошибка", "Error");
                return pin.Time == 0 ? Lang.T("Ожидание", "Waiting") : Lang.T("Готово", "Ready");
            }
        }

        public void SetLimit(int gib)
        {
            if (gib < 1 || gib > 1024) throw new IOException(Lang.T("Выберите от 1 до 1024 ГиБ.", "Choose between 1 and 1024 GiB."));
            lock (gate)
            {
                if (disposed) return;
                if (used + staging + inFlight + partialBytes > gib * GiB) throw new IOException(Lang.T("Сначала открепите часть папок.", "Unpin some folders first."));
                if (gib == state.Limit) return;
                Commit(state.Copies, gib);
                TrimPages(gib * GiB - used - staging - inFlight - partialBytes);
                RequestSync();
            }
        }

        public void Pin(string path)
        {
            if (!Valid(path)) throw new IOException(Lang.T("Выберите папку внутри диска Veldisk.", "Choose a folder inside the Veldisk drive."));
            lock (gate)
            {
                if (disposed || !online) throw new IOException(Lang.T("Для закрепления подключитесь к серверу.", "Connect to the server to pin folders."));
                FolderQuota folder;
                if (!allowed.TryGetValue(Top(path), out folder)) throw new IOException(Lang.T("Нет доступа к этой папке.", "You don't have access to this folder."));
                if (state.Copies.Any(p => Below(p.Path, path) || Below(path, p.Path)))
                    throw new IOException(Lang.T("Эта папка, её родитель или подпапка уже закреплена.", "This folder, its parent or a subfolder is already pinned."));
                warning = "";
                Commit(new List<PinCopy>(state.Copies) {
                    new PinCopy { Path = "/" + folder.name + path.Substring(Top(path).Length), Folder = ReadOnly(folder) }
                }, state.Limit);
                DropPages(path);
                RequestSync();
            }
        }

        public void Unpin(string path)
        {
            lock (gate)
            {
                if (disposed) return;
                var keep = state.Copies.FindAll(p => !Names.Equals(p.Path, path));
                if (keep.Count != state.Copies.Count) Commit(keep, state.Limit);
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                if (disposed) return;
                warning = "";
                Commit(new List<PinCopy>(), state.Limit);
                DropPages("/");
                progress = "";
            }
        }

        public void Authorize(FolderQuota[] folders, bool owner = false, bool sync = true)
        {
            if (folders == null) throw new ArgumentNullException("folders");
            lock (gate)
            {
                if (disposed) return;
                allowed = folders.ToDictionary(f => "/" + f.name, Names);
                mountKeys.Clear();
                this.owner = owner;
                online = true;
                PrunePages();
                bool migrated=false;
                var keep = state.Copies.FindAll(p => {
                    FolderQuota f;
                    if (!allowed.TryGetValue(Top(p.Path),out f)) return false;
                    if (p.Folder.id==null && f.id!=null) {
                        DropParts(p);
                        p.Folder.id=f.id;
                        migrated=true;
                    }
                    return SameMount(p.Folder, f)
                        && (owner || f.kind != "inbox");
                });
                if (keep.Count != state.Copies.Count || (keep.Count != 0 && state.Owner != owner))
                    Commit(keep, state.Limit, true);
                else if (migrated) Commit(keep,state.Limit);
                if (sync) RequestSync();
            }
        }

        public void Disconnect()
        {
            lock (gate)
            {
                online = pending = false;
                pendingPins.Clear();
                pendingAll = false;
                epoch++;
                progress = "";
            }
        }

        public void RevokeAll()
        {
            lock (gate)
            {
                if (disposed) return;
                Disconnect();
                owner = false;
                DropPages("/");
                if (state.Copies.Count != 0 || state.Owner) Commit(new List<PinCopy>(), state.Limit, true);
            }
        }

        public void RequestSync() { RequestSyncIfPinned(null); }

        // Join overlapping refresh requests. A directory event may refer
        // to an ancestor of a pin or an item somewhere inside that pin.
        internal void RequestSyncIfPinned(string[] changedPaths)
        {
            lock (gate)
            {
                if (disposed || !online || unavailable || state.Copies.Count == 0) return;
                if (changedPaths == null) pendingAll = true;
                else if (!pendingAll)
                {
                    foreach (string value in changedPaths)
                    {
                        if (String.IsNullOrEmpty(value)) continue;
                        var path = value.TrimEnd('/');
                        if (path.Length == 0) { pendingAll = true; break; }
                        foreach (var pin in state.Copies)
                            if (Below(pin.Path,path) || Below(path,pin.Path)) pendingPins.Add(pin.Path);
                    }
                    if (!pendingAll && pendingPins.Count == 0) return;
                }
                if (busy || moving) { pending = true; return; }
                busy = true;
                ThreadPool.QueueUserWorkItem(Run);
            }
        }

        private void Run(object unused)
        {
            while (true)
            {
                PinCopy[] todo;
                int cycle;
                lock (gate)
                {
                    if (disposed || !online) { busy = false; return; }
                    pending = false;
                    cycle = epoch;
                    todo = pendingAll ? state.Copies.ToArray()
                        : state.Copies.Where(p => pendingPins.Contains(p.Path)).ToArray();
                    pendingAll = false;
                    pendingPins.Clear();
                }
                foreach (var pin in todo)
                {
                    lock (gate)
                    {
                        if (cycle != epoch) break;
                        if (!state.Copies.Contains(pin)) continue;
                        current = pin.Path;
                    }
                    try { Sync(pin, cycle); }
                    catch (OperationCanceledException) { }
                    catch (Exception e)
                    {
                        lock (gate)
                        {
                            if (cycle != epoch || !state.Copies.Contains(pin)) continue;
                            var ex = e as DavException;
                            if (ex != null && ex.Code == 401) RevokeAll();
                            else if (ex != null && (ex.Code == 403 || ex.Code == 404))
                                Commit(state.Copies.FindAll(p => p != pin), state.Limit, true);
                            else errors[pin.Path] = e.Message;
                        }
                    }
                    finally
                    {
                        lock (gate) { current = null; progress = ""; staging = inFlight = received = 0; }
                    }
                }
                lock (gate)
                {
                    if (!pending) { busy = false; return; }
                }
            }
        }

        private void Check(PinCopy pin, int cycle)
        {
            if (epoch != cycle || !online || disposed || !state.Copies.Contains(pin))
                throw new OperationCanceledException();
        }

        private void Space(long size, long present = 0)
        {
            if (size < 0 || size > state.Limit * GiB - used - staging - partialBytes)
                throw new IOException(Lang.T("Не хватает лимита кеша для новой копии. Увеличьте лимит или открепите папку.", "Not enough cache space for this copy. Raise the limit or unpin a folder."));
            size = Math.Max(0, size - present);
            TrimPages(Math.Min(state.Limit * GiB - used - staging - partialBytes - Math.Max(inFlight,size),
                pageBytes + volume.AvailableFreeSpace - size - Reserve));
            if (volume.AvailableFreeSpace < size + Reserve)
                throw new IOException(Lang.T("Недостаточно места. После скачивания на диске должно остаться 512 МиБ.", "Not enough space. At least 512 MiB must remain free after the download."));
        }

        private int interactive;
        internal void BeginRead() { Interlocked.Increment(ref interactive); }
        internal void EndRead() { Interlocked.Decrement(ref interactive); }

        // Yield only outside gate, and for a bounded time. A long playback
        // session must not starve a requested offline copy indefinitely.
        private void YieldToReader()
        {
            for (int i=0; i<5 && Volatile.Read(ref interactive)>0; i++) Thread.Sleep(8);
        }

        private void Fetch(PinCopy pin, int cycle, Entry e, string path)
        {
            YieldToReader();
            long nextCheck = 0;
            int previous = -1;
            string label = Lang.T("Скачивание ", "Downloading ") + Path.GetFileName(e.Path);
            string key = CanResume(e) ? PinPrefix(pin) + PinKey(e.Path) : null;
            string target = key == null ? path : Path.Combine(root, key + ".ready");
            lock (gate)
            {
                Check(pin, cycle);
                long present = 0;
                if (key != null && partials.TryGetValue(key, out present))
                    ForgetPart(key, false);
                inFlight = e.Size;
                try { Space(e.Size, present); }
                catch
                {
                    if (present > 0) RememberPart(key);
                    throw;
                }
                progress = label;
            }
            bool fromServer = false;
            // DownloadPin reports the restored prefix first. Exclude all reused blocks.
            long serverDone = key == null ? 0 : -1;
            Action<long,long> report = delegate(long done, long total)
            {
                YieldToReader();
                lock (gate)
                {
                    Check(pin, cycle);
                    if (done < 0 || done > e.Size || (total >= 0 && total != e.Size)) throw Changed();
                    if (fromServer)
                    {
                        if (serverDone >= 0 && done > serverDone) Interlocked.Add(ref serverPinned, done - serverDone);
                        serverDone = done;
                    }
                    received = done;
                    if (done >= nextCheck)
                    {
                        // Out-of-order blocks may have extended the local file
                        // past the verified byte count. Reserve only the rest.
                        long present = done;
                        if (key != null)
                        {
                            var partial = new FileInfo(Path.ChangeExtension(target, ".part"));
                            if (partial.Exists) present = Math.Max(present, partial.Length);
                        }
                        Space(e.Size, present);
                        nextCheck = done + (16 << 20);
                    }
                    int percent = e.Size == 0 ? 100 : (int)(100.0 * done / e.Size);
                    if (percent != previous)
                    {
                        previous = percent;
                        progress = label + " · " + percent + "%";
                    }
                }
            };
            bool local = false;
            try
            {
                var attempt = TryDownload;
                if (attempt != null)
                {
                    try { local = attempt(e, target, report); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { local = false; }
                    if (!local) { Remove(target); nextCheck = 0; }
                }
                if (!local)
                {
                    lock (gate) Check(pin, cycle);
                    fromServer = true;
                    if (key == null) dav.Download(e.Path, target, report);
                    else dav.DownloadPin(e, target, report);
                }
                if (key != null) File.Move(target, path);
            }
            catch
            {
                if (key != null)
                {
                    Remove(target);
                    lock (gate)
                    {
                        if (state.Copies.Contains(pin)) RememberPart(key);
                        else ForgetPart(key, true);
                    }
                }
                throw;
            }
            if (!Regular(path) || new FileInfo(path).Length != e.Size) throw Changed();
            lock (gate)
            {
                Check(pin, cycle);
                staging += e.Size;
                received = inFlight = 0;
            }
        }

        private static IOException Changed()
        {
            return new IOException(Lang.T("Файлы изменились во время скачивания. Повторите синхронизацию.", "Files changed during download. Sync again."));
        }

        private void Sync(PinCopy pin, int cycle)
        {
            var next = new PinCopy { Path = pin.Path, Folder = pin.Folder };
            var prior = pin.Items.ToDictionary(n => n.Path, Names);
            var stack = new Stack<string>();
            var staged = new List<string>();
            stack.Push(pin.Path);
            bool complete = false, rootFound = false;
            try
            {
                while (stack.Count > 0)
                {
                    YieldToReader();
                    string dir = stack.Pop();
                    lock (gate) Check(pin, cycle);
                    var items = new Dictionary<string, Item>(Names);
                    bool downloaded = false;
                    var listing = dav.List(dir);
                    rootFound = true;
                    foreach (var e in listing)
                    {
                        lock (gate) Check(pin, cycle);
                        if (!Valid(e.Path) || Parent(e.Path) != dir || items.ContainsKey(e.Path) || e.Size < 0)
                            throw new IOException(Lang.T("Проверьте имена файлов в папке ", "Check the file names in ") + dir);
                        if (next.Items.Count >= MaxNodes) throw new IOException(Lang.T("Закрепите папку меньшего размера.", "Pin a smaller folder."));
                        var item = new Item { Path = e.Path, Size = e.IsDir ? 0 : e.Size, IsDir = e.IsDir,
                            ETag = e.ETag, Modified = e.Modified.Ticks };
                        if (e.IsDir) stack.Push(e.Path);
                        else
                        {
                            if (String.IsNullOrEmpty(e.ETag) && item.Modified == 0)
                                throw new IOException(Lang.T("Сервер не сообщил версию файла ", "The server did not return a version for ") + e.Path);
                            Item old;
                            if (prior.TryGetValue(e.Path, out old) && old.Matches(e) &&
                                File.Exists(Blob(old.Blob)) && new FileInfo(Blob(old.Blob)).Length == e.Size)
                                item.Blob = old.Blob;
                            else
                            {
                                item.Blob = Guid.NewGuid().ToString("N");
                                string filename = Blob(item.Blob);
                                staged.Add(filename);
                                Fetch(pin, cycle, e, filename);
                                downloaded = true;
                            }
                        }
                        items.Add(e.Path, item);
                        next.Items.Add(item);
                    }
                    // One extra PROPFIND per changed directory, never one per file.
                    if (downloaded)
                    {
                        YieldToReader();
                        var verified = dav.List(dir);
                        if (verified.Count != items.Count) throw Changed();
                        foreach (var e in verified)
                        {
                            Item item;
                            if (!items.TryGetValue(e.Path, out item) || !item.Matches(e)) throw Changed();
                        }
                    }
                }
                lock (gate)
                {
                    Check(pin, cycle);
                    if (next.Items.Count + state.Copies.Where(p => p != pin).Sum(p => p.Items.Count) > MaxNodes)
                        throw new IOException(Lang.T("В кеше может быть до 50 000 файлов и папок.", "The cache can hold up to 50,000 files and folders."));
                    DropParts(pin);
                    next.Time = DateTime.UtcNow.Ticks;
                    // A normal heartbeat should neither rewrite the entire index
                    // nor discard the lookup tables if no files have changed.
                    if (pin.Time != 0 && staged.Count == 0 && next.Items.Count == pin.Items.Count &&
                        next.Items.All(item => !item.IsDir || (prior.ContainsKey(item.Path) &&
                            prior[item.Path].Matches(item.Info()))))
                    {
                        pin.Time = next.Time;
                        errors.Remove(pin.Path);
                        return;
                    }
                    var copies = new List<PinCopy>(state.Copies);
                    copies[copies.IndexOf(pin)] = next;
                    Commit(copies, state.Limit);
                    staging = 0;
                    complete = true;
                }
            }
            catch (DavException ex)
            {
                // A file can disappear between PROPFIND and GET. This does
                // not mean that the entire pinned directory was removed.
                if (ex.Code == 404 && rootFound) throw Changed();
                throw;
            }
            finally
            {
                if (!complete) foreach (string file in staged) Remove(file);
            }
        }

        public Entry Find(string path)
        {
            lock (gate)
            {
                Item item;
                return !disposed && files.TryGetValue(path, out item) ? item.Info() : null;
            }
        }

        public List<Entry> List(string path)
        {
            lock (gate)
            {
                List<Item> items;
                if (disposed || !children.TryGetValue(path, out items)) return null;
                return items.ConvertAll(i => i.Info());
            }
        }

        private FileStream Open(Item item)
        {
            string path = Blob(item.Blob);
            try
            {
                if (!Regular(path)) return null;
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length == item.Size) return file;
                file.Dispose();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        public Stream OpenPinned(string path, string etag, long size)
        {
            lock (gate)
            {
                Item item;
                if (disposed || !online || String.IsNullOrEmpty(etag) ||
                    !files.TryGetValue(path, out item) || item.Path != path || item.IsDir ||
                    item.Size != size || item.ETag != etag) return null;
                return Open(item);
            }
        }

        public int Read(string path, long offset, byte[] buffer, int count)
        {
            return ReadCore(path, null, offset, buffer, count);
        }

        public int ReadVerified(Entry expected, long offset, byte[] buffer, int count)
        {
            return ReadCore(expected.Path, expected, offset, buffer, count);
        }

        private int ReadCore(string path, Entry expected, long offset, byte[] buffer, int count)
        {
            FileStream file;
            lock (gate)
            {
                Item item;
                if (disposed || !files.TryGetValue(path, out item) || item.IsDir ||
                    (expected != null && !item.Matches(expected))) return -1;
                file = Open(item);
            }
            if (file == null) return -1;
            using (file)
            {
                file.Position = offset;
                int bytes = 0;
                while (bytes < count)
                {
                    int n = file.Read(buffer, bytes, count - bytes);
                    if (n == 0) break;
                    bytes += n;
                }
                return bytes;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (!disposed) SavePages();
                disposed = true;
                Disconnect();
            }
        }
    }
}
