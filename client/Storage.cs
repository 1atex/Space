using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace SpaceDrive
{
    // One instance per account. The mount supplies an account-specific cache directory.
    internal sealed partial class Storage : IDisposable
    {
        private const int Block = 512 * 1024;
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly Dav dav;
        internal Dav MigrationClient { get { return dav; } }
        private readonly string cache;
        private readonly object gate = new object();
        private bool largeQueue;
        private Dictionary<string, Pending> pending = new Dictionary<string, Pending>(Names);
        // Editors frequently close the original and save through a temporary
        // file. Retain the last version actually read, even after invalidation.
        private readonly Dictionary<string,string> observed=new Dictionary<string,string>(Names);
        private readonly Dictionary<string, Listing> directories = new Dictionary<string, Listing>(Names);
        private readonly Dictionary<string, long> totals = new Dictionary<string, long>(Names);
        private readonly List<Page> pages = new List<Page>();
        private readonly List<Page> imageHeads = new List<Page>();
        private const int SmallBlock = 64 * 1024, HeadCount = 8;
        private static readonly HashSet<string> Images = new HashSet<string>(Names) {
            ".jpg",".jpeg",".png",".gif",".webp",".heic",".tif",".tiff",".avif",".bmp"
        };
        private static readonly HashSet<string> Videos = new HashSet<string>(Names) {
            ".mp4",".m4v",".mkv",".webm",".avi",".mov",".wmv",".mpeg",".mpg",".ts",".m2ts"
        };
        private readonly Thread worker;
        private readonly FileStream lease;
        private readonly DateTime mounted = DateTime.UtcNow;
        private volatile bool stopping;
        private volatile int countPending;
        private volatile int percent = -1;
        public int Percent { get { return percent; } }
        private volatile string sending = "", fetching = "", problem = "";
        private string recovery = "";
        private long used;

        private sealed class Listing
        {
            public DateTime Until;
            public Dictionary<string, Entry> Children;
        }
        private sealed class Page
        {
            public string Path, ETag;
            public bool CanPromote, Prefetched;
            public long Offset, Size;
            public DateTime Modified;
            public byte[] Bytes;
            public int Count;
            public bool Matches(Entry e)
            {
                return Path==e.Path && ETag==e.ETag && Modified==e.Modified && Size==e.Size;
            }
        }
        private sealed partial class Pending
        {
            public string Path, Id, RootId, Problem;
            public string Session, TransferError, BaseTag, Conflict;
            public volatile string AccessError;
            public long Released, Confirmed, Submitted, Covered;
            public bool Sparse, Legacy, NonLinear, Cancelling, Rebuilding;
            public bool Backpressure, Linked, Finalizing;
            public Meter Speed;
            public bool Fresh, Uploading, Ready, Loading, Delivered;
            public DateTime Next, Modified;
            public int Attempts;
            public FileStream Stream;
            public long Size, Original;
            public string Data { get { return Id + ".data"; } }
            public string Marker { get { return Id + (Ready ? ".queue" : ".editing"); } }
            public Entry Info()
            {
                return new Entry { Path = Path, Size = Size, Modified = Modified, IsDir = false, ETag=BaseTag };
            }
        }

        internal readonly OfflineStore Local;
        internal volatile Func<Entry,long,byte[],int,bool> ReadLan;
        internal volatile bool Offline;
        internal Action<FolderQuota[]> OnDisconnected = null;
        internal Action<string> OnConflict = null;
        public Storage(Dav dav, string cacheDir, OfflineStore local = null, bool disconnected = false,
                       FolderQuota[] roots = null)
        {
            this.dav = dav;
            Local = local;
            cache = Path.GetFullPath(cacheDir);
            Directory.CreateDirectory(cache);
            lease = File.Open(Path.Combine(cache, ".owner"), FileMode.OpenOrCreate,
                              FileAccess.ReadWrite, FileShare.None);
            try
            {
                paused = File.Exists(Path.Combine(cache, ".paused"));
                Restore("*.queue", true);
                Restore("*.editing", false);
                // Apply the current grants before a restored job can reach the wire.
                ChangedFolders(roots, disconnected);
                worker = new Thread(Pump) { IsBackground = true, Name = "Space uploads" };
                LoadRecords();
                worker.Start();
            }
            catch { lease.Dispose(); throw; }
        }

        public bool Busy { get { return countPending != 0; } }
        public string Error { get { return problem; } }
        public long Used { get { return Math.Max(0L, Interlocked.Read(ref used)); } }
        public string Status
        {
            get
            {
                if (paused && countPending > 0) return Lang.T("Отправка приостановлена · ", "Uploads paused · ") + countPending;
                if (sending.Length != 0) return sending;
                if (fetching.Length != 0) return fetching;
                return countPending == 0 ? Lang.T("Подключено", "Connected") : Lang.T("Локальных изменений: ", "Local changes: ") + countPending;
            }
        }

        private void UpdateStatus()
        {
            countPending = pending.Count;
            if (countPending >= 1024) largeQueue = true;
            string message = recovery;
            long total = 0;
            if(policy==null){foreach(long n in totals.Values) total+=n;}
            else foreach(FolderQuota f in policy) total+=f.usedBytes;
            foreach (Pending p in pending.Values)
            {
                if (!String.IsNullOrEmpty(p.TransferError)) message = p.TransferError;
                if (p.AccessError != null && !p.Cancelling) message = p.AccessError;
                if (!String.IsNullOrEmpty(p.Problem)) message = p.Problem;
                if (!p.Loading) total += p.Size - p.Original;
            }
            Interlocked.Exchange(ref used, total);
            problem = message;
        }

        private static string Parent(string path)
        {
            int i = path.LastIndexOf('/');
            return i <= 0 ? "/" : path.Substring(0, i);
        }

        private static string Leaf(string path) { return path.Substring(path.LastIndexOf('/') + 1); }
        private static string Child(string dir, string leaf) { return dir == "/" ? "/" + leaf : dir + "/" + leaf; }
        private static bool Below(string item, string path)
        {
            return Names.Equals(item, path) || item.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
        }
        private void Writable(string path)
        {
            if (String.IsNullOrEmpty(path) || path[0] != '/' || Parent(path) == "/" ||
                path.EndsWith("/", StringComparison.Ordinal) || path.Contains("//") ||
                path.IndexOfAny(new char[] { '\\', '\r', '\n', '\0' }) >= 0)
                throw new UnauthorizedAccessException(Lang.T("Создавайте файлы внутри доступной папки.", "Create files inside an accessible folder."));
            foreach (string part in path.Split('/'))
                if (part == "." || part == "..") throw new UnauthorizedAccessException();
            if (!CanWrite(path)) throw new UnauthorizedAccessException(Lang.T("Доступно только чтение.", "Read-only access."));
        }
        private void Check()
        {
            if (stopping) throw new ObjectDisposedException("Storage");
        }

        // A crash cannot promote a partially written file to a completed upload.
        // Payloads with an editing marker remain locally readable after a restart.
        private void Restore(string pattern, bool ready)
        {
            foreach (string marker in Directory.GetFiles(cache, pattern))
            {
                try
                {
                    string value = File.ReadAllText(marker, Utf8);
                    var state = RestoreStage(ref value);
                    if (value.Length < 2 || (value[0] != '+' && value[0] != '=')) throw new InvalidDataException();
                    string path = value.Substring(1);
                    Writable(path);
                    if (pending.ContainsKey(path)) throw new InvalidDataException();
                    Pending p = new Pending { Path = path, Id = Path.ChangeExtension(marker, null),
                                              Fresh = value[0] == '+', Ready = ready };
                    p.RootId = state.RootId;
                    p.Session = state.Session;
                    p.BaseTag = state.BaseTag;
                    p.Released = state.Released;
                    p.Cancelling = state.Cancelling;
                    p.Held = state.Held;
                    p.Priority = state.Priority;
                    FileInfo data = new FileInfo(p.Data);
                    p.Size = data.Length;
                    if (p.Released > p.Size) throw new InvalidDataException();
                    p.Confirmed = p.Submitted = p.Released;
                    p.NonLinear = !ready;
                    p.Modified = data.LastWriteTimeUtc;
                    if (!ready) p.Problem = Lang.T("Запись прервалась. Проверьте и сохраните файл заново: ", "Write interrupted. Check and save the file again: ") + p.Path;
                    pending.Add(path, p);
                }
                catch (Exception)
                {
                    recovery = Lang.T("Не удалось восстановить часть очереди. Проверьте каталог ", "Some queued files could not be restored. Check ") + cache;
                }
            }
        }

        private static void Mark(Pending p, string name, bool fresh)
        {
            string temp = p.Id + ".tmp";
            byte[] data = Utf8.GetBytes(StageHeader(p) + (fresh ? "+" : "=") + name);
            using (FileStream f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                f.Write(data, 0, data.Length);
                f.Flush(true);
            }
            if (File.Exists(p.Marker)) File.Replace(temp, p.Marker, null);
            else File.Move(temp, p.Marker);
            p.Path = name;
            p.Fresh = fresh;
        }

        // gate serializes namespace operations. Network transfers of file contents
        // run outside the gate, so a large upload cannot stall unrelated reads.
        private Listing Children(string dir)
        {
            Listing list;
            if (directories.TryGetValue(dir, out list) && list.Until > DateTime.UtcNow) return list;
            return Remember(dir, FetchDirectory(dir));
        }
        private Listing Remember(string dir, List<Entry> fetched)
        {
            if (directories.Count >= 128)
            {
                string oldest = null;
                DateTime until = DateTime.MaxValue;
                foreach (var kv in directories) if(kv.Value.Until < until){oldest=kv.Key;until=kv.Value.Until;}
                if(oldest!=null) directories.Remove(oldest);
            }
            Listing list = new Listing { Children = new Dictionary<string, Entry>(fetched.Count, Names) };
            long size = 0;
            foreach (Entry e in fetched)
            {
                if (Names.Equals(e.Path, dir)) continue;
                if (!list.Children.ContainsKey(e.Path)) list.Children.Add(e.Path, e);
                if (!e.IsDir) size += e.Size;
            }
            list.Until = DateTime.UtcNow.AddSeconds(6);
            directories[dir] = list;
            if (policy == null) totals[dir] = size;
            foreach (Pending p in pending.Values)
            {
                if (!Names.Equals(Parent(p.Path), dir)) continue;
                Entry e;
                p.Original = list.Children.TryGetValue(p.Path, out e) ? e.Size : 0;
            }
            UpdateStatus();
            return list;
        }

        private Entry Find(string path)
        {
            if (path == "/") return new Entry { Path = "/", Modified = mounted, IsDir = true };
            Pending p;
            if (pending.TryGetValue(path, out p) && !p.Loading && p.AccessError==null) return p.Info();
            string parent = Parent(path);
            Listing list;
            if (!directories.TryGetValue(parent, out list) || list.Until <= DateTime.UtcNow)
            {
                Entry dir = Find(parent);
                if (dir == null || !dir.IsDir) return null;
                list = Children(dir.Path);
            }
            Entry e;
            return list.Children.TryGetValue(path, out e) ? e : null;
        }

        public Entry Stat(string path)
        {
            if (Offline && path!="/") return Local.Find(path);
            if (path!="/") Warm(Parent(path));
            lock (gate)
            {
                Check();
                if(Offline && path!="/")return Local.Find(path);
                try { return Find(path); }
                catch (DavException ex) { if (ex.Code == 404) return null; throw; }
            }
        }

        private string Folder(string path)
        {
            Entry e = Find(path);
            if (e == null || !e.IsDir) throw new DirectoryNotFoundException(path);
            return e.Path;
        }

        public List<Entry> List(string path)
        {
            if (!Offline) Warm(path);
            lock (gate)
            {
                Check();
                if (Offline)
                {
                    var entries=Local.List(path);
                    if(entries!=null)return entries;
                    if(path=="/")return new List<Entry>();
                    throw new DirectoryNotFoundException(path);
                }
                string dir = Folder(path);
                var all = Children(dir).Children;
                if (pending.Count == 0) return new List<Entry>(all.Values);
                var result = new List<Entry>(all.Count + Math.Min(pending.Count,128));
                foreach (Entry entry in all.Values)
                {
                    Pending job;
                    if (!pending.TryGetValue(entry.Path,out job) || job.Loading || job.AccessError!=null) result.Add(entry);
                }
                foreach (Pending p in pending.Values)
                    if (!p.Loading && p.AccessError==null && Names.Equals(Parent(p.Path), dir)) result.Add(p.Info());
                return result;
            }
        }


        public void Refresh()
        {
            lock (gate)
            {
                version++;
                directories.Clear();
                ClearReads();
                foreach (Pending p in pending.Values)
                    if (p.Ready && !p.Uploading && p.Attempts > 0) p.Next = DateTime.UtcNow;
                wake.Set();
            }
        }

        private void Invalidate(string path)
        {
            version++;
            directories.Remove(Parent(path));
            foreach (string key in new List<string>(directories.Keys))
                if (Below(key, path)) directories.Remove(key);
            foreach (string key in new List<string>(totals.Keys))
                if (Below(key, path)) totals.Remove(key);
            pages.RemoveAll(delegate(Page page) { return Below(page.Path, path); });
            imageHeads.RemoveAll(delegate(Page page) { return Below(page.Path, path); });
            if (streamFile!=null && Below(streamFile.Path,path)) streamFile=null;
        }

        private void Unoccupied(string path, Pending except)
        {
            foreach (Pending p in pending.Values)
                if (p != except && Below(p.Path, path)) throw new IOException(Lang.T("Файл ещё синхронизируется: ", "File still syncing: ") + p.Path);
        }

        public void Mkdir(string path)
        {
            Writable(path);
            lock (gate)
            {
                Check();
                if (Find(path) != null) throw new IOException(Lang.T("Папка уже существует", "Folder already exists"));
                string target = Child(Folder(Parent(path)), Leaf(path));
                dav.Mkdir(target);
                Invalidate(target);
            }
        }

        public bool CanDelete(string path)
        {
            lock (gate)
            {
                Check();
                if (Parent(path) == "/" || !CanWrite(path)) return false;
                foreach (Pending p in pending.Values)
                    if (Below(p.Path, path)) return false;
                return true;
            }
        }

        public void Delete(string path)
        {
            Writable(path);
            lock (gate)
            {
                Check();
                Unoccupied(path, null);
                Entry src = Find(path);
                if (src == null) throw new FileNotFoundException(path);
                dav.Delete(src.Path);
                Invalidate(src.Path);
                if (!src.IsDir && totals.ContainsKey(Parent(path))) totals[Parent(path)] -= src.Size;
                UpdateStatus();
            }
        }

        private static string CaptureTag(string tag)
        {
            // An unsupported validator is an explicit no-match, never a
            // reason to silently fall back to an unconditional overwrite.
            if(String.IsNullOrEmpty(tag)||Utf8.GetByteCount(tag)>512||
                tag.IndexOfAny(new[]{'\0','\r','\n'})>=0)return "";
            return tag;
        }

        private string ObservedTag(string path, Entry entry,string openedTag=null)
        {
            string value;
            if(observed.TryGetValue(path,out value)){
                // Another local handle may have previewed a newer version while
                // the writer was open. Neither validator is safe on disagreement.
                if(openedTag!=null&&CaptureTag(openedTag)!=value)return "";
                return value;
            }
            if(openedTag!=null)return CaptureTag(openedTag);
            return entry==null?null:CaptureTag(entry.ETag);
        }

        private static string ConflictName(string target)
        {
            string leaf=Leaf(target);
            string ext=Path.GetExtension(leaf);
            if(Utf8.GetByteCount(ext)>32||ext==leaf)ext="";
            string stem=leaf.Substring(0,leaf.Length-ext.Length);
            string suffix=Lang.T(" (конфликт ", " (conflict ")+Guid.NewGuid().ToString("N").Substring(0,12)+")"+ext;
            while(stem.Length>0&&Utf8.GetByteCount(stem+suffix)>255){
                int n=stem.Length-1;
                if(n>0&&Char.IsLowSurrogate(stem[n]))n--;
                stem=stem.Substring(0,n);
            }
            return Child(Parent(target),stem+suffix);
        }

        public string Move(string path, string newPath, bool replace)
        {
            Writable(path);
            Writable(newPath);
            lock (gate)
            {
                Check();
                Pending queued;
                pending.TryGetValue(path, out queued);
                if (queued != null && (queued.AccessError!=null || !queued.Ready || queued.Uploading || queued.Rebuilding || queued.Cancelling))
                    throw new IOException(Lang.T("Файл используется: ", "File in use: ") + path);
                Unoccupied(path, queued);
                Unoccupied(newPath, queued);
                Entry src = Find(path);
                if (src == null) throw new FileNotFoundException(path);
                string target = Child(Folder(Parent(newPath)), Leaf(newPath));
                if (src.Path == target) return target;
                Entry dst = Names.Equals(path, newPath) ? null : Find(target);
                if (dst != null)
                {
                    if (!replace || dst.IsDir || src.IsDir) throw new IOException(Lang.T("Имя уже занято: ", "Name already in use: ") + target);
                    target = dst.Path;
                }
                bool localOnly = queued != null && queued.Fresh;
                if (queued != null && queued.Session != null) ResetStage(queued);
                bool same=Names.Equals(path,target);
                string tag=replace&&!same&&!src.IsDir?ObservedTag(target,dst):null;
                if (!localOnly){
                    try{dav.Move(src.Path,target,same||tag!=null,tag);}
                    catch(DavException err){
                        if(err.Code!=412||!replace||same||src.IsDir)throw;
                        target=ConflictName(target);
                        dav.Move(src.Path,target,false);
                        var notify=OnConflict;
                        if(notify!=null)ThreadPool.QueueUserWorkItem(delegate{try{notify(target);}catch(Exception){}});
                    }
                }
                if (queued != null)
                {
                    string before=queued.BaseTag;
                    string origin=queued.RootId;
                    queued.RootId=RootId(target);
                    if(localOnly)queued.BaseTag=tag;
                    try{Mark(queued,target,localOnly&&tag==null);}
                    catch{queued.BaseTag=before;queued.RootId=origin;throw;}
                    pending.Remove(path);
                    pending.Add(target, queued);
                    queued.Next = DateTime.UtcNow.AddSeconds(2);
                    if (localOnly && dst != null) queued.Original = dst.Size;
                }
                observed.Remove(path);
                observed.Remove(target);
                Invalidate(path);
                Invalidate(target);
                UpdateStatus();
                return target;
            }
        }

        private static string Progress(string verb, string path, long done, long total)
        {
            return verb + " " + Leaf(path) + (total > 0 ? " · " + (int)(100.0 * done / total) + "%" : "");
        }

        // Called with gate held. Reserve the name while downloading the original.
        private Pending Edit(string path, bool create, bool discard, string openedTag=null)
        {
            Check();
            if (!CanWrite(path)) throw new UnauthorizedAccessException(path);
            Pending p;
            if (pending.TryGetValue(path, out p))
            {
                if (p.AccessError!=null) throw new UnauthorizedAccessException(p.AccessError);
                if (create || p.Loading || p.Rebuilding || p.Cancelling || (p.Uploading && p.Stream == null))
                    throw new IOException(Lang.T("Файл используется: ", "File in use: ") + path);
                if (p.Stream != null) return p;
                if (p.Session != null) ResetStage(p);
                if (p.Ready)
                {
                    File.Move(p.Marker, p.Id + ".editing");
                    p.Ready = false;
                    p.NonLinear = true;
                }
            }
            else
            {
                Entry e = Find(path);
                if (create && e != null) throw new IOException(Lang.T("Файл уже существует", "File already exists"));
                if (!create && e == null && !(discard&&openedTag!=null)) throw new FileNotFoundException(path);
                if (e != null && e.IsDir) throw new UnauthorizedAccessException(path);
                string target = e == null ? Child(Folder(Parent(path)), Leaf(path)) : e.Path;
                p = new Pending { Path = target, Id = Path.Combine(cache, Guid.NewGuid().ToString("N")), RootId=RootId(target),
                                  BaseTag = create ? null : ObservedTag(target,e,openedTag) ?? "",
                                  Fresh = create, Original = e == null ? 0 : e.Size, Loading = true };
                pending.Add(target, p);
                UpdateStatus();
                try
                {
                    if (create || discard || e.Size == 0)
                    {
                        using (FileStream f = File.Open(p.Data, FileMode.CreateNew, FileAccess.Write)) { }
                    }
                    else
                    {
                        Monitor.Exit(gate);
                        try
                        {
                            dav.Download(target, p.Data, delegate(long n, long total)
                            {
                                if (stopping) throw new OperationCanceledException();
                                fetching = Progress(Lang.T("Загрузка", "Loading"), target, n, total);
                            });
                            RecordIncoming(target,e.Size);
                        }
                        finally { fetching = ""; Monitor.Enter(gate); }
                        Check();
                    }
                    Mark(p, target, create);
                }
                catch
                {
                    pending.Remove(target);
                    UpdateStatus();
                    try { File.Delete(p.Data); } catch (IOException) { }
                    throw;
                }
                p.Loading = false;
            }
            p.Stream = new FileStream(p.Data, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 65536);
            p.Sparse = create && UploadSparse.Enable(p.Stream);
            p.Backpressure = p.Sparse;
            p.TransferError = null;
            p.Problem = null;
            p.Size = p.Stream.Length;
            p.Modified = DateTime.UtcNow;
            pages.RemoveAll(delegate(Page page) { return Names.Equals(page.Path, p.Path); });
            imageHeads.RemoveAll(delegate(Page page) { return Names.Equals(page.Path, p.Path); });
            if (streamFile!=null && Names.Equals(streamFile.Path,p.Path)) streamFile=null;
            UpdateStatus();
            return p;
        }

        public void Create(string path)
        {
            Writable(path);
            lock (gate) { Edit(path, true, true); }
        }

        internal static bool LocalDiskFull(Exception ex)
        {
            return ex is IOException && (ex.HResult == unchecked((int)0x80070070) ||
                ex.HResult == unchecked((int)0x80070027));
        }

        private string DiskFullMessage()
        {
            return Lang.T("Нет места на ПК. Освободите место на ", "PC storage is full. Free up space on ") +
                Path.GetPathRoot(cache) + Lang.T(" и повторите копирование.", " and copy the file again.");
        }

        private void Change(Pending p, long offset, byte[] buffer, int count)
        {
            long before = p.Size;
            try
            {
                if (offset < p.Submitted && p.Session != null)
                {
                    ResetStage(p);
                    p.NonLinear = true;
                }
                if (buffer != null && offset > p.Covered) p.NonLinear = true;
                if (buffer != null && p.Backpressure && !p.NonLinear)
                    WaitForSpace(p);
                if (buffer == null) p.Stream.SetLength(offset);
                else
                {
                    if (p.Stream.Position != offset) p.Stream.Position = offset;
                    p.Stream.Write(buffer, 0, count);
                }
                p.Size = p.Stream.Length;
                if (buffer == null) p.Covered = Math.Min(p.Covered, offset);
                else if (offset <= p.Covered) p.Covered = Math.Max(p.Covered, offset + count);
                p.Modified = DateTime.UtcNow;
                Interlocked.Add(ref used, p.Size - before);
                if (Local!=null && (p.Size>>28)>(before>>28)) Local.CheckVolume();
                if (Streamable(p) && !p.Uploading) wake.Set();
            }
            catch (Exception ex)
            {
                p.Problem = LocalDiskFull(ex) ? DiskFullMessage() : Lang.T("Ошибка локальной записи. Файл не отправлен: ", "Local write failed. File not uploaded: ") + p.Path;
                UpdateStatus();
                throw;
            }
        }

        public void Write(string path, long offset, byte[] buffer, int count, string openedTag=null)
        {
            Writable(path);
            if (buffer == null || count < 0 || count > buffer.Length || offset < 0 ||
                offset > Int64.MaxValue - count) throw new ArgumentOutOfRangeException();
            if (count == 0) return;
            lock (gate) { Change(Edit(path, false, false,openedTag), offset, buffer, count); }
        }

        public void Truncate(string path, long size,string openedTag=null)
        {
            Writable(path);
            if (size < 0) throw new ArgumentOutOfRangeException("size");
            lock (gate) { Change(Edit(path, false, size == 0,openedTag), size, null, 0); }
        }

        public void Flush(string path)
        {
            lock (gate)
            {
                Check();
                Pending p;
                if (!pending.TryGetValue(path, out p) || p.Stream == null) return;
                try { p.Stream.Flush(true); }
                catch (Exception ex)
                {
                    p.Problem = LocalDiskFull(ex) ? DiskFullMessage() : Lang.T("Не удалось записать файл на локальный диск: ", "Could not write to local disk: ") + p.Path;
                    UpdateStatus();
                    throw;
                }
            }
        }

        public void Commit(string path)
        {
            lock (gate)
            {
                Check();
                Pending p;
                if (!pending.TryGetValue(path, out p) || p.Stream == null) return;
                try
                {
                    p.Stream.Flush(true);
                    p.Stream.Dispose();
                    p.Stream = null;
                    if (p.Problem != null) throw new IOException(p.Problem);
                    if (p.Fresh && !p.NonLinear && p.Covered > 0 && p.Covered < p.Size)
                        throw new IOException(Lang.T("Копирование не завершено.", "Copy incomplete."));
                    File.Move(p.Marker, p.Id + ".queue");
                    p.Ready = true;
                    p.Attempts = 0;
                    p.Next = DateTime.UtcNow.AddMilliseconds(p.Session == null ? 1200 : 0);
                    wake.Set();
                }
                catch (Exception ex)
                {
                    p.Problem = LocalDiskFull(ex) ? DiskFullMessage() : Lang.T("Изменения не попали в очередь. Проверьте копию: ", "Changes could not be queued. Check the copy: ") + p.Data;
                    UpdateStatus();
                    throw;
                }
            }
        }

        private static int ReadLocal(FileStream f, long offset, byte[] buffer, int count)
        {
            f.Position = offset;
            int done = 0;
            while (done < count)
            {
                int n = f.Read(buffer, done, count - done);
                if (n == 0) break;
                done += n;
            }
            return done;
        }

        private readonly object[] lanes = { new object(), new object(), new object(), new object() };

        // Each miss owns its buffer exclusively until publication. Hits copy under
        // gate, so an evicted page cannot be reused until the last copy finishes.
        private static int CopyPage(Page page,long pos,byte[] buffer,int at,int remaining)
        {
            int from=(int)(pos-page.Offset);
            int take=Math.Min(remaining,page.Count-from);
            if(take<=0)throw new EndOfStreamException();
            Buffer.BlockCopy(page.Bytes,from,buffer,at,take);
            return take;
        }
        private readonly Page[] sparePages=new Page[4];
        private int cachePages = TransferLimits.CacheMiB * 2;

        private void ResizePages()
        {
            int target = TransferLimits.CacheMiB * 2;
            if (target == cachePages) return;
            cachePages = target;
            if (pages.Count > target) pages.RemoveRange(target, pages.Count - target);
            Array.Clear(sparePages, 0, sparePages.Length);
        }

        internal void ApplyCacheLimit()
        {
            // A network operation may own the gate. Never block the settings window.
            if (!Monitor.TryEnter(gate)) return;
            try { ResizePages(); }
            finally { Monitor.Exit(gate); }
        }
        private Entry streamFile;
        private long streamEnd, streamBytes, streamVersion;
        private bool readingAhead;
        private Page inFlightPage;

        private void ClearReads()
        {
            pages.Clear();
            imageHeads.Clear();
            streamFile=null;
            Array.Clear(sparePages,0,sparePages.Length);
        }

        private Page Spare()
        {
            for(int i=0;i<sparePages.Length;i++)
            {
                Page p=sparePages[i];
                if(p!=null){sparePages[i]=null;return p;}
            }
            return null;
        }

        private void Publish(Page page)
        {
            pages.Insert(0,page);
            if(pages.Count<=cachePages)return;
            for(int i=0;i<sparePages.Length;i++)
                if(sparePages[i]==null){sparePages[i]=pages[cachePages];break;}
            pages.RemoveAt(cachePages);
        }

        // Detect playback rather than Explorer's single probe or a seek.
        // A single worker per mount reads at most two blocks into the SAME
        // limited RAM pool. It never schedules a second pass onto disk.
        private void ObservePlayback(Entry e,long offset,int count,long seen)
        {
            if(eco || Local==null || Local.DataSaver || String.IsNullOrEmpty(e.ETag) ||
                !Videos.Contains(Path.GetExtension(e.Path))) return;
            lock(gate)
            {
                if(eco || stopping || Offline || version!=seen || pending.ContainsKey(e.Path))return;
                bool sequential=streamFile!=null && streamFile.Path==e.Path && streamFile.ETag==e.ETag &&
                    streamFile.Modified==e.Modified && streamFile.Size==e.Size && streamEnd==offset && streamVersion==seen;
                streamBytes=sequential ? streamBytes+count : count;
                streamEnd=offset+count;
                streamFile=e;
                streamVersion=seen;
                if(!sequential || streamBytes<128*1024 || readingAhead || streamEnd>=e.Size)return;
                long next=streamEnd-(streamEnd%Block);
                if(next<streamEnd)next+=Math.Min((long)Block,e.Size-next);
                int depth=streamBytes>=4L*Block ? Math.Min(2,cachePages-1) : 1;
                for(int i=0;i<depth && next<e.Size;i++)
                {
                    if(!HasFullPage(e,next))
                    {
                        readingAhead=ThreadPool.QueueUserWorkItem(delegate { ReadAhead(e,next,depth-i,seen); });
                        return;
                    }
                    next+=Math.Min((long)Block,e.Size-next);
                }
            }
        }

        private bool HasFullPage(Entry e,long start)
        {
            foreach(Page p in pages)
                if(p.Offset==start && p.Matches(e) && p.Count==Math.Min((long)Block,e.Size-start))return true;
            return false;
        }

        private bool StillPlaying(Entry e,long start,long seen)
        {
            return !eco && !stopping && !Offline && version==seen && streamFile!=null &&
                streamFile.Path==e.Path && streamFile.ETag==e.ETag && streamFile.Modified==e.Modified &&
                streamEnd>start-2L*Block && streamEnd<=start+Block && !pending.ContainsKey(e.Path) &&
                !HasFullPage(e,start);
        }

        private void ReadAhead(Entry e,long start,int depth,long seen)
        {
            try
            {
                for(int i=0;i<depth && start<e.Size;i++)
                {
                    if(eco || !Local.CanPrefetch(e,start))return;
                    int length=(int)Math.Min(Block,e.Size-start);
                    Page p;
                    lock(gate)
                    {
                        if(!StillPlaying(e,start,seen))return;
                        p=Spare() ?? new Page();
                        p.Path=e.Path;p.Offset=start;p.ETag=e.ETag;p.Size=e.Size;p.Modified=e.Modified;
                        p.CanPromote=false;p.Prefetched=true;
                        inFlightPage=p;
                    }
                    if(p.Bytes==null || p.Bytes.Length<length)p.Bytes=new byte[length];
                    var peer=ReadLan;
                    bool verified=peer!=null && peer(e,start,p.Bytes,length);
                    p.Count=verified ? length : dav.ReadVersioned(e.Path,start,p.Bytes,length,e.ETag,out verified);
                    if(!verified || p.Count!=length || !Local.CanPrefetch(e,start,false))return;
                    lock(gate)
                    {
                        if(!StillPlaying(e,start,seen))return;
                        Publish(p);
                        inFlightPage=null;
                        Monitor.PulseAll(gate);
                    }
                    start+=length;
                }
            }
            catch(Exception) { /* Speculation is optional. A real read reports any errors. */ }
            finally
            {
                lock(gate)
                {
                    inFlightPage=null;
                    readingAhead=false;
                    Monitor.PulseAll(gate);
                }
            }
        }

        private int ReadPage(Entry e,long pos,byte[] buffer,int at,int remaining,FolderQuota grant)
        {
            long aligned=pos-pos%Block;
            // Thumbnails and small reads on metered links don't need a 512 KiB GET.
            // Prefer a complete disk block when present, preserving its digest and key.
            bool head=e.Size>SmallBlock && pos<SmallBlock && remaining<=SmallBlock &&
                Images.Contains(Path.GetExtension(e.Path));
            bool compact=e.Size>SmallBlock && (head || (Local!=null && Local.DataSaver && remaining<Block));
            if(compact && Local!=null && Local.HasPage(e.Path,aligned))compact=head=false;
            long start=compact ? pos-pos%SmallBlock : aligned;
            int span=Block;
            if(compact)
            {
                // One request even for an unaligned 128 KiB read. Stay
                // within a single disk key so an existing block can win.
                int units=((int)(pos-start)+remaining+SmallBlock-1)/SmallBlock;
                span=head ? SmallBlock : Math.Min(units*SmallBlock,Block-(int)(start-aligned));
            }
            int length=(int)Math.Min(span,e.Size-start);
            int lane=(int)(((aligned/Block) ^ (long)(uint)Names.GetHashCode(e.Path)) % lanes.Length);
            // Wait before taking a demand lane. An unrelated seek or
            // file never queues behind speculative network traffic.
            lock(gate)
                if(inFlightPage!=null && inFlightPage.Offset==aligned && inFlightPage.Matches(e))
                    Monitor.Wait(gate,200);
            lock(lanes[lane])
            {
                Page fresh=null;
                bool promote=false;
                long seen;
                lock(gate)
                {
                    ValidateGrant(e.Path,grant);
                    lastPageRead=DateTime.UtcNow;
                    ResizePages();
                    if(head)
                    {
                        for(int i=0;i<imageHeads.Count;i++)
                        {
                            Page cached=imageHeads[i];
                            if(!cached.Matches(e))continue;
                            imageHeads.RemoveAt(i);
                            imageHeads.Insert(0,cached);
                            return CopyPage(cached,pos,buffer,at,remaining);
                        }
                    }
                    for(int i=0;i<pages.Count;i++)
                    {
                        Page found=pages[i];
                        if(found.Offset<=pos && found.Offset+found.Count>pos && found.Matches(e))
                        {
                            pages.RemoveAt(i);
                            if(found.Prefetched)
                            {
                                found.Prefetched=false;
                                RecordIncoming(e.Path,found.Count);
                            }
                            // A second pass may hit RAM before the first block
                            // was evicted. Temporarily take exclusive ownership
                            // so disk I/O never runs under the namespace lock.
                            if (!compact && pos == start && found.CanPromote && found.Count==length)
                            {
                                fresh = found;
                                promote = true;
                                break;
                            }
                            pages.Insert(0,found);
                            return CopyPage(found,pos,buffer,at,remaining);
                        }
                    }
                    seen=version;
                    if(head)
                    {
                        if(imageHeads.Count>=HeadCount){fresh=imageHeads[HeadCount-1];imageHeads.RemoveAt(HeadCount-1);}
                    }
                    else if (!promote)
                    {
                        if(pages.Count>=cachePages){fresh=pages[cachePages-1];pages.RemoveAt(cachePages-1);}
                        else fresh=Spare();
                    }
                }
                if(fresh==null)fresh=new Page();
                if(fresh.Bytes==null||fresh.Bytes.Length<length)
                    fresh.Bytes=new byte[length];
                fresh.Path=e.Path;fresh.Offset=start;fresh.Size=e.Size;
                fresh.ETag=e.ETag;fresh.Modified=e.Modified;
                bool admit = false;
                fresh.CanPromote = fresh.Prefetched = false;
                if (promote)
                    Local.KeepPage(e,start,fresh.Bytes,length,true,grant);
                else if (!compact && Local != null && Local.TryPage(e, start, fresh.Bytes, length, out admit, !eco))
                    fresh.Count = length;
                else
                {
                    var peer = ReadLan;
                    bool verified = peer != null && peer(e,start,fresh.Bytes,length);
                    fresh.Count = verified ? length : dav.ReadVersioned(e.Path,start,fresh.Bytes,length,e.ETag,out verified);
                    RecordIncoming(e.Path,fresh.Count);
                    if (admit && verified && fresh.Count == length)
                        Local.KeepPage(e,start,fresh.Bytes,length,false,grant);
                    fresh.CanPromote = !compact && Local != null && verified && !admit && pos == start;
                }
                if(fresh.Count!=length)throw new IOException(Lang.T("Размер файла изменился, откройте его заново.", "File size changed. Reopen it."));
                int copied=CopyPage(fresh,pos,buffer,at,remaining);
                lock(gate)
                {
                    ValidateGrant(e.Path,grant);
                    if(!eco && version==seen && !pending.ContainsKey(e.Path))
                    {
                        if(head)
                        {
                            imageHeads.Insert(0,fresh);
                            if(imageHeads.Count>HeadCount)imageHeads.RemoveAt(HeadCount);
                        }
                        else if(!HasFullPage(e,start)) Publish(fresh);
                    }
                }
                return copied;
            }
        }

        public int Read(string path, long offset, byte[] buffer, int count)
        {
            if (buffer == null || count < 0 || count > buffer.Length || offset < 0)
                throw new ArgumentOutOfRangeException();
            if (count == 0) return 0;
            Interlocked.Increment(ref activeReads);
            try { return ReadCore(path, offset, buffer, count); }
            finally { Interlocked.Decrement(ref activeReads); }
        }

        private int ReadCore(string path, long offset, byte[] buffer, int count)
        {
            Entry e = null;
            FolderQuota grant=null;
            long seen;
            lock (gate)
            {
                Check();
                seen=version;
                if (!Offline)
                {
                    Pending p;
                    if (pending.TryGetValue(path, out p) && !p.Loading && p.AccessError==null)
                    {
                        if (offset < p.Released) return ReadReleased(p, offset, buffer, count);
                        if (p.Stream != null) return ReadLocal(p.Stream, offset, buffer, count);
                        using (FileStream f = File.Open(p.Data, FileMode.Open, FileAccess.Read, FileShare.Read))
                            return ReadLocal(f, offset, buffer, count);
                    }
                    grant=ReadGrant(path);
                    e = Find(path);
                    if (e == null) throw new FileNotFoundException(path);
                    if (e.IsDir) throw new UnauthorizedAccessException(path);
                    if(!String.IsNullOrEmpty(e.ETag)){
                        if(observed.Count>=256&&!observed.ContainsKey(path)){
                            using(var it=observed.Keys.GetEnumerator())if(it.MoveNext())observed.Remove(it.Current);
                        }
                        if(!observed.ContainsKey(path)||offset==0)observed[path]=CaptureTag(e.ETag);
                    }
                }
            }
            if (e == null)
            {
                int saved = Local.Read(path,offset,buffer,count);
                if(saved<0)throw new FileNotFoundException(path);
                return saved;
            }
            if (offset >= e.Size) return 0;
            int done = 0, needed = (int)Math.Min(count, e.Size - offset);
            if(Local!=null)Local.BeginRead();
            try
            {
                if (Local != null)
                {
                    int saved = Local.ReadVerified(e,offset,buffer,count);
                    if(saved>=0)
                    {
                        lock(gate)ValidateGrant(e.Path,grant);
                        return saved;
                    }
                }
                if (Offline) throw new IOException(Lang.T("Откройте сохранённую копию заново.", "Reopen the saved copy."));
                while (done < needed)
                    done += ReadPage(e,offset+done,buffer,done,needed-done,grant);
            }
            finally { if(Local!=null)Local.EndRead(); }
            ObservePlayback(e,offset,done,seen);
            return done;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (stopping) return;
                stopping = true;
                wake.Set();
                Monitor.PulseAll(gate);
                foreach (Pending p in pending.Values)
                {
                    if (p.Stream == null) continue;
                    try { p.Stream.Dispose(); } catch (IOException) { }
                    p.Stream = null;
                }
                ClearReads();
            }
            // Incomplete writes retain their .editing marker. A closing mount never
            // publishes them as if Cleanup had successfully committed a full file.
            worker.Join(1500);
        }
    }
}
