using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace SpaceDrive
{
    internal sealed partial class OfflineStore
    {
        private readonly string home;
        private bool moving, unavailable;
        private const int PageLimit = 16384, PageSize = 512 * 1024;
        private const string Catalog = "automatic.idx", Marker = ".space-account";
        private long pageBytes;
        private bool dirty;
        private DateTime nextSave = DateTime.UtcNow.AddMinutes(1);
        private readonly LinkedList<Block> lru = new LinkedList<Block>();
        private readonly Dictionary<PageKey,LinkedListNode<Block>> pages =
            new Dictionary<PageKey,LinkedListNode<Block>>();
        private readonly Dictionary<string,Interest> heat = new Dictionary<string,Interest>(Names);
        private readonly Dictionary<string,PageSeries> pageCounts = new Dictionary<string,PageSeries>(Names);
        private readonly Dictionary<string,string> mountKeys = new Dictionary<string,string>(Names);

        private sealed class PageSeries
        {
            public string Path, Tag, Mount;
            public int Count;
        }

        private void IndexPage(Block b, bool restored)
        {
            PageSeries series;
            if (!pageCounts.TryGetValue(b.Path,out series))
            {
                series = new PageSeries { Path=b.Path, Tag=b.Tag, Mount=b.Mount };
                pageCounts.Add(b.Path,series);
            }
            // Catalog v2 repeats these strings for every 512 KiB. Share only exact
            // matches so validation still sees case changes and older versions.
            if (series.Path == b.Path) b.Path = series.Path;
            if (series.Tag == b.Tag) b.Tag = series.Tag;
            else series.Tag = b.Tag;
            if (series.Mount == b.Mount) b.Mount = series.Mount;
            else series.Mount = b.Mount;
            series.Count++;
            pages.Add(new PageKey(b.Path,b.Offset),restored ? lru.AddLast(b) : lru.AddFirst(b));
            pageBytes += b.Length;
        }

        // Explorer asks once per visible entry. Never touch the disk or
        // wait on a move, catalog flush or download from that callback.
        // 0 cloud, 1 pinned, 2 partial cache, 3 syncing, 4 sync error.
        internal int CacheState(string path)
        {
            if (String.IsNullOrEmpty(path) || path[0]!='/' || path=="/" || !Monitor.TryEnter(gate)) return 0;
            try
            {
                if (disposed || unavailable || (online && !HasGrant(path))) return 0;
                for (string p=path; p!="/"; p=Parent(p))
                {
                    if (!pinRoots.Contains(p)) continue;
                    if (Names.Equals(current,p)) return 3;
                    if (errors.ContainsKey(p)) return 4;
                    if (files.ContainsKey(path)) return 1;
                    return online && (pendingAll || pendingPins.Contains(p)) ? 3 : 0;
                }
                return online && pageCounts.ContainsKey(path) ? 2 : 0;
            }
            finally { Monitor.Exit(gate); }
        }

        internal bool DataSaver { get { return state.Saver; } }
        internal void SetDataSaver(bool enabled)
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("OfflineStore");
                if (enabled != state.Saver) Commit(state.Copies,state.Limit,saver:enabled);
            }
        }

        private sealed class Interest
        {
            public string Tag;
            public long Last;
            public bool Warm;
        }

        private sealed class Block
        {
            public string Path, Tag, Mount;
            public Guid Id;
            public long Offset, Size, Modified;
            public int Length;
            public byte[] Hash;
        }

        internal string Location { get { lock (gate) return root; } }
        internal long AutoBytes { get { lock (gate) return pageBytes; } }
        internal bool Unavailable { get { lock (gate) return unavailable; } }

        private struct PageKey : IEquatable<PageKey>
        {
            private readonly string path;
            private readonly long offset;
            internal PageKey(string path, long offset) { this.path=path; this.offset=offset; }
            public bool Equals(PageKey other) { return offset==other.offset && Names.Equals(path,other.path); }
            public override bool Equals(object obj) { return obj is PageKey && Equals((PageKey)obj); }
            public override int GetHashCode() { return Names.GetHashCode(path) ^ offset.GetHashCode(); }
        }

        private static string PageName(Guid id)
        {
            return "page-" + id.ToString("N") + ".bin";
        }

        private string PageFile(Block page) { return Path.Combine(root, PageName(page.Id)); }

        private static byte[] Digest(byte[] bytes, int length)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes, 0, length);
        }

        // All auto-cache operations are optional. A full, disconnected, or
        // read-only cache volume must never make a remote read fail.
        private void LoadPages()
        {
            string file = Path.Combine(root, Catalog);
            if (!File.Exists(file)) return;
            var live = new HashSet<Guid>();
            try
            {
                if (!Regular(file) || new FileInfo(file).Length > MaxIndex) throw new InvalidDataException();
                using (var reader = new BinaryReader(File.OpenRead(file), Encoding.UTF8))
                {
                    if (reader.ReadInt32() != 2) throw new InvalidDataException();
                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        var b = new Block {
                            Id = Guid.ParseExact(reader.ReadString(), "N"), Path = reader.ReadString(), Tag = reader.ReadString(), Mount = reader.ReadString(),
                            Offset = reader.ReadInt64(), Size = reader.ReadInt64(), Modified = reader.ReadInt64(),
                            Length = reader.ReadInt32(), Hash = reader.ReadBytes(32)
                        };
                        if (pages.Count >= PageLimit || b.Hash.Length != 32 || !Valid(b.Path) ||
                            b.Length <= 0 || b.Length > PageSize || b.Offset < 0 ||
                            b.Size < b.Length || b.Offset > b.Size - b.Length ||
                            !Strong(b.Tag) || !live.Add(b.Id)) throw new InvalidDataException();
                        if (pages.ContainsKey(new PageKey(b.Path,b.Offset))) throw new InvalidDataException();
                        if (!File.Exists(PageFile(b))) continue;
                        IndexPage(b,true);
                    }
                }
            }
            catch (Exception)
            {
                pages.Clear(); pageCounts.Clear(); lru.Clear(); pageBytes = 0; live.Clear();
                dirty = true;
            }
            // Only page files allocated by Space, never the upload spool or pins.
            try
            {
                foreach (string path in Directory.EnumerateFiles(root,"page-*.bin"))
                {
                    string name = Path.GetFileName(path);
                    if (name.Length != 41) continue;
                    Guid id;
                    if (Guid.TryParseExact(name.Substring(5,32), "N", out id) &&
                        name == PageName(id) && !live.Contains(id)) Remove(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SavePages()
        {
            if (!dirty || unavailable) return;
            string target = Path.Combine(root, Catalog);
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                EnsureRoot();
                using (var writer = new BinaryWriter(new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None), Encoding.UTF8))
                {
                    writer.Write(2);
                    foreach (var b in lru)
                    {
                        writer.Write(b.Id.ToString("N")); writer.Write(b.Path); writer.Write(b.Tag); writer.Write(b.Mount);
                        writer.Write(b.Offset); writer.Write(b.Size); writer.Write(b.Modified);
                        writer.Write(b.Length); writer.Write(b.Hash);
                        if (writer.BaseStream.Position > MaxIndex) throw new IOException(Lang.T("Слишком большой индекс кеша.", "Cache index too large."));
                    }
                }
                Replace(temp,target);
                dirty = false;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { Remove(temp); nextSave = DateTime.UtcNow.AddMinutes(1); }
        }

        private static void Replace(string temp, string target)
        {
            if (File.Exists(target)) File.Replace(temp,target,null);
            else File.Move(temp,target);
        }

        private void Evict(LinkedListNode<Block> node)
        {
            if (moving) epoch++;
            Block b = node.Value;
            pages.Remove(new PageKey(b.Path,b.Offset));
            if (--pageCounts[b.Path].Count==0) pageCounts.Remove(b.Path);
            lru.Remove(node);
            pageBytes -= b.Length;
            dirty = true;
            Remove(PageFile(b));
        }

        private void TrimPages(long max)
        {
            while (lru.Last != null && pageBytes > max) Evict(lru.Last);
        }

        // Recover a small margin to avoid repeatedly pruning single blocks.
        // Only disposable automatic pages are eligible, never offline pins.
        private void TrimForPressure(long available)
        {
            if (available < Reserve)
                TrimPages(Math.Max(0,pageBytes - (Reserve + (128L<<20) - available)));
        }

        private int checkingVolume;
        private DateTime nextIdleCheck;
        internal void CheckVolume(bool idle = false)
        {
            if (!Monitor.TryEnter(gate)) return;
            try
            {
                if (disposed || moving || unavailable || pageBytes == 0) return;
                var now = DateTime.UtcNow;
                if (idle && now < nextIdleCheck && (!dirty || now < nextSave)) return;
                if (Interlocked.Exchange(ref checkingVolume,1)!=0) return;
                nextIdleCheck = now.AddMinutes(5);
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        lock (gate)
                        {
                            if (disposed || moving || unavailable || pageBytes==0) return;
                            TrimForPressure(volume.AvailableFreeSpace);
                            if (DateTime.UtcNow >= nextSave) SavePages();
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    finally { Interlocked.Exchange(ref checkingVolume,0); }
                });
            }
            finally { Monitor.Exit(gate); }
        }

        private void DropPages(string path)
        {
            for (var n = lru.First; n != null;)
            {
                var next = n.Next;
                if (path == "/" || Below(n.Value.Path,path)) Evict(n);
                n = next;
            }
            heat.Clear();
            SavePages();
        }

        private void PrunePages()
        {
            for (var n = lru.First; n != null;)
            {
                var next = n.Next;
                if (!HasGrant(n.Value.Path) || !MatchesMount(n.Value) || !Automatic(Parent(n.Value.Path))) Evict(n);
                n = next;
            }
            TrimPages(state.Limit * GiB - used - staging - inFlight - partialBytes);
            if (DateTime.UtcNow >= nextSave) SavePages();
        }

        private bool HasGrant(string path)
        {
            FolderQuota f;
            return allowed != null && allowed.TryGetValue(Top(path), out f) && (owner || f.kind != "inbox");
        }

        private string MountKey(string path)
        {
            string top=Top(path), key;
            if (mountKeys.TryGetValue(top,out key)) return key;
            var f=allowed[top];
            key=f.workspaceId + "\n" + f.kind + "\n" + f.personalUser;
            if (f.id!=null) key+="\n"+f.id;
            mountKeys.Add(top,key);
            return key;
        }

        private bool MatchesMount(Block b)
        {
            string key=MountKey(b.Path);
            if (b.Mount==key) return true;
            // Older catalogs have only the three workspace fields. Upgrade
            // those keys once, never rebind an already identified root.
            if (allowed[Top(b.Path)].id==null || key.LastIndexOf('\n')!=b.Mount.Length ||
                !key.StartsWith(b.Mount,StringComparison.Ordinal)) return false;
            b.Mount=key;
            dirty=true;
            return true;
        }

        internal bool Automatic(string path)
        {
            lock (gate)
            {
                for (string p = path; ; p = Parent(p))
                {
                    bool mode;
                    if (state.Modes.TryGetValue(p,out mode)) return mode;
                    if (p == "/") return true;
                }
            }
        }

        internal void SetAutomatic(string path, bool enabled)
        {
            lock (gate)
            {
                CheckMoving();
                if (disposed || !online && path != "/") throw new IOException(Lang.T("Для смены режима подключитесь к серверу.", "Connect to the server to change modes."));
                if (path != "/") ValidateSelection(path);
                var modes = new Dictionary<string,bool>(state.Modes, Names);
                var keep = state.Copies;
                if (path != "/")
                {
                    keep = state.Copies.FindAll(p => !Below(p.Path,path));
                    foreach (string k in modes.Keys.Where(k => Below(k,path)).ToArray()) modes.Remove(k);
                }
                modes[path] = enabled;
                if (modes.Count > 4096) throw new IOException(Lang.T("Слишком много правил для папок.", "Too many folder rules."));
                Commit(keep, state.Limit, false, modes);
                if (!enabled) DropPages(path);
            }
        }

        private void ValidateSelection(string path)
        {
            if (!Valid(path) || online && !HasGrant(path))
                throw new IOException(Lang.T("Выберите доступную папку на диске Veldisk.", "Choose an accessible folder on the Veldisk drive."));
            if (state.Copies.Any(p => !Names.Equals(path,p.Path) && Below(path,p.Path)))
                throw new IOException(Lang.T("Эта папка находится внутри закреплённой. Сначала открепите родительскую папку.", "This folder is inside a pinned folder. Unpin the parent first."));
        }

        internal void FreeSpace(string path)
        {
            lock (gate)
            {
                CheckMoving();
                ValidateSelection(path);
                var keep = state.Copies.FindAll(p => !Below(p.Path,path));
                if (keep.Count != state.Copies.Count) Commit(keep,state.Limit);
                DropPages(path);
            }
        }

        internal void ClearAutomatic()
        {
            lock (gate) { CheckMoving(); DropPages("/"); }
        }

        private static bool Strong(string tag)
        {
            return tag != null && tag.Length >= 3 && tag.Length <= 512 &&
                tag[0] == '"' && tag[tag.Length-1] == '"';
        }

        private bool Eligible(Entry e)
        {
            return online && !disposed && !moving && !unavailable && !e.IsDir && Strong(e.ETag) &&
                HasGrant(e.Path) && Automatic(Parent(e.Path)) &&
                !state.Copies.Any(p => Below(e.Path,p.Path));
        }

        internal bool CanPrefetch(Entry e,long offset,bool starting = true)
        {
            if (DataSaver || (starting && Volatile.Read(ref interactive)!=0) || !Monitor.TryEnter(gate)) return false;
            try
            {
                return !state.Saver && Eligible(e) && !pages.ContainsKey(new PageKey(e.Path,offset));
            }
            finally { Monitor.Exit(gate); }
        }

        internal bool HasPage(string path,long offset)
        {
            lock (gate) return pages.ContainsKey(new PageKey(path,offset));
        }

        // Admit a file only after a re-read or backward seek. A first pass
        // through a large video should not copy the full video onto the SSD.
        internal bool TryPage(Entry e, long offset, byte[] bytes, int length, out bool admit, bool observe = true)
        {
            admit = false;
            lock (gate)
            {
                if (!Eligible(e)) return false;
                var key = new PageKey(e.Path,offset);
                LinkedListNode<Block> node;
                if (pages.TryGetValue(key,out node))
                {
                    Block b = node.Value;
                    if (b.Tag == e.ETag && b.Mount == MountKey(e.Path) && b.Size == e.Size && b.Modified == e.Modified.Ticks &&
                        b.Path == e.Path && b.Length == length)
                    {
                        try
                        {
                            string path = PageFile(b);
                            if (Regular(path))
                            {
                                using (var src = File.OpenRead(path))
                                {
                                    if (src.Length != length) throw new InvalidDataException();
                                    for (int p = 0; p < length;)
                                    {
                                        int got = src.Read(bytes,p,length-p);
                                        if (got <= 0) throw new EndOfStreamException();
                                        p += got;
                                    }
                                }
                                if (Digest(bytes,length).SequenceEqual(b.Hash))
                                {
                                    lru.Remove(node); lru.AddFirst(node);
                                    dirty = true;
                                    return true;
                                }
                            }
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    Evict(node);
                }
                if (!observe) return false;
                Interest h;
                if (!heat.TryGetValue(e.Path,out h) || h.Tag != e.ETag)
                {
                    if (heat.Count >= 512) heat.Clear();
                    heat[e.Path] = new Interest { Tag = e.ETag, Last = offset };
                    return false;
                }
                h.Warm |= offset <= h.Last;
                h.Last = offset;
                admit = h.Warm;
                return false;
            }
        }

        internal void KeepPage(Entry e, long offset, byte[] bytes, int length, bool reread = false,
                               FolderQuota grant = null)
        {
            lock (gate)
            {
                Interest h;
                if (!Eligible(e) || (grant!=null && !SameMount(grant,allowed[Top(e.Path)])) ||
                    !heat.TryGetValue(e.Path, out h) || h.Tag != e.ETag ||
                    length <= 0 || length > PageSize || offset < 0 || offset > e.Size - length) return;
                h.Warm |= reread;
                if (!h.Warm) return;
                if (pages.ContainsKey(new PageKey(e.Path,offset))) return;
                var b = new Block { Path=e.Path, Tag=e.ETag, Modified=e.Modified.Ticks, Offset=offset,
                    Size=e.Size, Length=length, Mount=MountKey(e.Path), Id=Guid.NewGuid() };
                long room = state.Limit * GiB - used - staging - inFlight - partialBytes - length;
                if (room < 0) return;
                string file = PageFile(b);
                bool created=false;
                try
                {
                    EnsureRoot();
                    if (!File.Exists(Path.Combine(root,Catalog)))
                    {
                        dirty = true;
                        SavePages();
                        if (dirty) return;
                    }
                    TrimPages(Math.Min(room, pageBytes + volume.AvailableFreeSpace - Reserve - length));
                    if (pages.Count >= PageLimit) Evict(lru.Last);
                    if (volume.AvailableFreeSpace < Reserve + length) return;
                    b.Hash = Digest(bytes,length);
                    using (var output = new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        created = true;
                        output.Write(bytes,0,length);
                    }
                    IndexPage(b,false);
                    dirty = true;
                    if (DateTime.UtcNow >= nextSave) SavePages();
                }
                catch (IOException) { if (created) Remove(file); }
                catch (UnauthorizedAccessException) { if (created) Remove(file); }
            }
        }

        private void CheckMoving()
        {
            if (moving) throw new IOException(Lang.T("Дождитесь окончания переноса кеша.", "Wait for the cache move to finish."));
            if (unavailable) throw new IOException(Lang.T("Подключите диск кеша и перезапустите Veldisk.", "Connect the cache drive and restart Veldisk."));
        }

        private void SetLocation(string path)
        {
            root = path;
            index = Path.Combine(root,"index.json");
            volume = new DriveInfo(Path.GetPathRoot(root));
        }

        private void InitLocation()
        {
            SetLocation(home);
            if (!File.Exists(home+".location")) return;
            try
            {
                string location = File.ReadAllText(home+".location");
                CheckLocation(location);
                SetLocation(location);
            }
            catch (Exception)
            {
                unavailable = true;
                warning = Lang.T("Диск кеша недоступен. Подключите его и перезапустите Veldisk.", "Cache drive unavailable. Connect it and restart Veldisk.");
            }
        }

        private static void ValidateFolder(string path)
        {
            if (String.IsNullOrEmpty(path) || path.Length < 3 || path[1] != ':' ||
                path[2] != '\\' || !Directory.Exists(path)) throw new IOException(Lang.T("Выберите существующую локальную папку.", "Choose an existing local folder."));
            var disk = new DriveInfo(Path.GetPathRoot(path));
            if (disk.DriveType != DriveType.Fixed || !Names.Equals(disk.DriveFormat,"NTFS"))
                throw new IOException(Lang.T("Выберите локальный диск NTFS вне Veldisk.", "Choose a local NTFS drive outside Veldisk."));
            for (DirectoryInfo d=new DirectoryInfo(path); d!=null; d=d.Parent)
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(Lang.T("Выберите папку без ссылок и точек подключения.", "Choose a folder without links or mount points."));
        }

        private void CheckLocation(string path)
        {
            ValidateFolder(path);
            var basename = Path.GetFileName(path);
            if (!basename.StartsWith("SpaceCache-",StringComparison.Ordinal) || !IsId(basename.Substring(11)))
                throw new IOException(Lang.T("Проверьте папку кеша.", "Check the cache folder."));
            string name = Path.Combine(path,Marker);
            if (!Regular(name) || File.ReadAllText(name) != Path.GetFileName(home))
                throw new IOException(Lang.T("Не удалось подтвердить папку кеша.", "Could not verify the cache folder."));
        }

        internal void MoveCache(string directory, Action<long,long> report)
        {
            string parent = Path.GetFullPath(directory);
            ValidateFolder(parent);
            string dest = Path.Combine(parent,"SpaceCache-"+Guid.NewGuid().ToString("N"));
            if (dest.Length > 178) throw new IOException(Lang.T("Выберите более короткий путь.", "Choose a shorter path."));
            var keys = new List<string>();
            string source;
            State previous;
            int cycle;
            long total;
            lock (gate)
            {
                CheckMoving();
                if (busy) throw new IOException(Lang.T("Дождитесь окончания обновления закреплённых папок.", "Wait for pinned folders to finish updating."));
                if (disposed) throw new ObjectDisposedException("Veldisk");
                source = root;
                string spool = home.Substring(0,home.Length-".offline".Length);
                foreach (var path in new[]{source, home, spool})
                    if (dest.StartsWith(path+@"\",StringComparison.OrdinalIgnoreCase))
                        throw new IOException(Lang.T("Выберите папку вне рабочего каталога Veldisk.", "Choose a folder outside the Veldisk working directory."));
                EnsureRoot();
                if (!File.Exists(index)) Commit(state.Copies,state.Limit);
                SavePages();
                if (dirty) throw new IOException(Lang.T("Не удалось сохранить индекс автоматического кеша.", "Could not save the automatic cache index."));
                previous = state;
                cycle = epoch;
                keys.AddRange(files.Values.Where(v=>!v.IsDir).Select(v=>"blob-"+v.Blob+".bin"));
                keys.AddRange(lru.Select(v=>PageName(v.Id)));
                foreach (string key in partials.Keys)
                {
                    keys.Add(key + ".part");
                    keys.Add(key + ".map");
                }
                keys.Add("index.json");
                if (File.Exists(Path.Combine(source,Catalog))) keys.Add(Catalog);
                total = used + pageBytes + partialBytes;
                moving = true;
            }
            bool switched = false;
            var created = new List<string>();
            var locator = home+".location";
            var temp = locator+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                var target = new DriveInfo(Path.GetPathRoot(dest));
                if (target.AvailableFreeSpace < total + Reserve)
                    throw new IOException(Lang.T("Недостаточно места для копий и запаса 512 МиБ.", "Not enough space for the copies and the 512 MiB reserve."));
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(true,false);
                var identity = WindowsIdentity.GetCurrent().User;
                security.AddAccessRule(new FileSystemAccessRule(identity,FileSystemRights.FullControl,
                    InheritanceFlags.ObjectInherit|InheritanceFlags.ContainerInherit,PropagationFlags.None,AccessControlType.Allow));
                Directory.CreateDirectory(dest,security);
                string mark = Path.Combine(dest,Marker);
                using (var writer = new StreamWriter(new FileStream(mark,FileMode.CreateNew,FileAccess.Write,FileShare.None)))
                {
                    created.Add(mark);
                    writer.Write(Path.GetFileName(home));
                }
                CheckLocation(dest);
                long done = 0;
                var bytes = new byte[128 << 10];
                foreach (string k in keys)
                {
                    string from = Path.Combine(source,k), to = Path.Combine(dest,k);
                    if (!Regular(from)) throw new IOException(Lang.T("Файлы кеша изменились. Повторите перенос.", "Cache files changed. Try moving them again."));
                    using (var file = new FileStream(from,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
                    using (var output = new FileStream(to,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        created.Add(to);
                        int n;
                        while ((n = file.Read(bytes,0,bytes.Length)) > 0)
                        {
                            lock (gate) if (disposed || epoch!=cycle || state!=previous)
                                throw new IOException(Lang.T("Доступ изменился. Повторите перенос.", "Access changed. Try the move again."));
                            output.Write(bytes,0,n);
                            done += n;
                            if (report != null) report(Math.Min(done,total),total);
                        }
                        output.Flush(true);
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(locator));
                File.WriteAllText(temp,dest);
                lock (gate)
                {
                    if (disposed || epoch!=cycle || state!=previous || dirty)
                        throw new IOException(Lang.T("Содержимое кеша изменилось. Повторите перенос.", "The cache changed. Try the move again."));
                    Replace(temp,locator);
                    SetLocation(dest);
                    switched = true;
                }
                foreach (string k in keys) Remove(Path.Combine(source,k));
                if (!Names.Equals(source,home)) Remove(Path.Combine(source,Marker));
            }
            finally
            {
                Remove(temp);
                if (!switched) foreach (string path in created) Remove(path);
                lock (gate)
                {
                    moving = false;
                    if (pending) RequestSync();
                }
            }
        }
    }
}
