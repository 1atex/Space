using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace SpaceDrive
{
    internal sealed class SpaceFs : FileSystemBase
    {
        private readonly Storage storage;
        private long lastAccess;
        internal long IdleMilliseconds
        {
            get
            {
                long last = System.Threading.Interlocked.Read(ref lastAccess);
                if (last == 0) return long.MaxValue;
                long elapsed = Stopwatch.GetTimestamp() - last;
                return (long)(elapsed * (1000.0 / Stopwatch.Frequency));
            }
        }
        internal const int IdleDelay = 45000;
        internal bool RecentAccess { get { return IdleMilliseconds < IdleDelay; } }

        // Shell volume, attribute and security probes are not user activity.
        private void Accessed()
        {
            System.Threading.Interlocked.Exchange(ref lastAccess, Stopwatch.GetTimestamp());
            storage.LeaveEco();
        }
        internal volatile WorkspaceView View=new WorkspaceView(null,false);
        private Entry ParentEntry(string key)
        {
            var v=View;
            return Lookup(v.Resolve(Parent(v.Show(key))));
        }
        private long sizeLimit;
        public long Capacity {set {System.Threading.Interlocked.Exchange(ref sizeLimit,value);} }
        private readonly byte[] security;
        private readonly DateTime mounted = DateTime.UtcNow;
        private readonly Dictionary<string, Node> nodes =
            new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        private volatile string lastError = "";
        public string LastError { get { return lastError; } }

        // All open handles to a file share its length and current path. A read-only
        // Explorer preview must not commit a writer's file when the preview closes.
        private sealed class Node
        {
            public string Path;
            public string BaseTag;
            public FileInfo Info;
            public int Handles, Writers;
            public bool Dirty, Deleted;
        }

        // A presence heartbeat must never wait for an Explorer callback or
        // perform DAV I/O. Omit a busy node until the following heartbeat.
        static readonly string[] NoEdits=new string[0];
        internal string[] EditingPaths()
        {
            List<string> result=null;
            if(!System.Threading.Monitor.TryEnter(nodes))return NoEdits;
            try{
                foreach(Node n in nodes.Values){
                    if(!System.Threading.Monitor.TryEnter(n))continue;
                    try{if(n.Writers>0&&!n.Deleted&&!DirectoryNode(n)){
                        if(result==null)result=new List<string>();
                        result.Add(n.Path);
                    }}
                    finally{System.Threading.Monitor.Exit(n);}
                }
            }finally{System.Threading.Monitor.Exit(nodes);}
            return result==null?NoEdits:result.ToArray();
        }

        private sealed class Handle
        {
            public Node File;
            public bool Writer, Cleaned;
        }

        private sealed class DirectoryPage
        {
            public readonly List<KeyValuePair<string, Entry>> Items =
                new List<KeyValuePair<string, Entry>>();
            public FileInfo Folder;
            public int Next;

            public void Add(string name, Entry entry, string marker)
            {
                if (marker == null || StringComparer.OrdinalIgnoreCase.Compare(name, marker) > 0)
                    Items.Add(new KeyValuePair<string, Entry>(name, entry));
            }
        }

        public SpaceFs(Storage backend, long capacityBytes)
        {
            if (backend == null) throw new ArgumentNullException("backend");
            storage = backend;
            Capacity = Math.Max(0L, capacityBytes);
            using (var identity = WindowsIdentity.GetCurrent())
            {
                string sid = identity.User.Value;
                var acl = new RawSecurityDescriptor("O:" + sid + "G:" + sid +
                    "D:P(A;;FA;;;SY)(A;;FA;;;" + sid + ")");
                security = new byte[acl.BinaryLength];
                acl.GetBinaryForm(security, 0);
            }
        }

        public override int Init(object host)
        {
            var volume = (FileSystemHost)host;
            volume.FileSystemName = "Space";
            volume.SectorSize = 512;
            volume.SectorsPerAllocationUnit = 8;
            volume.MaxComponentLength = 255;
            volume.CasePreservedNames = true;
            volume.CaseSensitiveSearch = false;
            volume.UnicodeOnDisk = true;
            volume.PersistentAcls = false;
            volume.NamedStreams = false;
            volume.ReparsePoints = false;
            volume.FileInfoTimeout = 1000;
            volume.DirInfoTimeout = 1000;
            volume.VolumeInfoTimeout = 3000;
            volume.VolumeCreationTime = (ulong)mounted.ToFileTimeUtc();
            volume.VolumeSerialNumber = 0x53504143;
            volume.PostCleanupWhenModifiedOnly = false;
            volume.FlushAndPurgeOnCleanup = true;
            volume.PassQueryDirectoryPattern = false;
            volume.PassQueryDirectoryFileName = true;
            return STATUS_SUCCESS;
        }

        public override int GetVolumeInfo(out VolumeInfo result)
        {
            ulong used = (ulong)Math.Max(0L, storage.Used);
            result = new VolumeInfo();
            result.SetVolumeLabel("Veldisk");
            ulong capacity=(ulong)System.Threading.Interlocked.Read(ref sizeLimit);
            result.TotalSize = capacity;
            result.FreeSize = used < capacity ? capacity - used : 0;
            return STATUS_SUCCESS;
        }

        public override int SetVolumeLabel(string label, out VolumeInfo result)
        {
            GetVolumeInfo(out result);
            return label == "Veldisk" ? STATUS_SUCCESS : STATUS_ACCESS_DENIED;
        }

        public override int ExceptionHandler(Exception ex)
        {
            if (Storage.LocalDiskFull(ex)) return STATUS_DISK_FULL;
            var dav = ex as DavException;
            if (dav != null)
            {
                switch (dav.Code)
                {
                    case 0: return STATUS_NETWORK_UNREACHABLE;
                    case 400: case 414: return STATUS_OBJECT_NAME_INVALID;
                    case 401: case 403: case 405: return STATUS_ACCESS_DENIED;
                    case 404: case 410: return STATUS_OBJECT_NAME_NOT_FOUND;
                    case 408: case 504: return STATUS_IO_TIMEOUT;
                    case 409: case 412: return STATUS_OBJECT_NAME_COLLISION;
                    case 413: return STATUS_FILE_TOO_LARGE;
                    case 423: return STATUS_SHARING_VIOLATION;
                    case 429: case 503: return STATUS_NETWORK_BUSY;
                    case 507: return STATUS_DISK_FULL;
                    default: return STATUS_UNEXPECTED_IO_ERROR;
                }
            }
            if (ex is FileNotFoundException) return STATUS_OBJECT_NAME_NOT_FOUND;
            if (ex is DirectoryNotFoundException) return STATUS_OBJECT_PATH_NOT_FOUND;
            if (ex is UnauthorizedAccessException) return STATUS_ACCESS_DENIED;
            if (ex is ArgumentException || ex is PathTooLongException) return STATUS_OBJECT_NAME_INVALID;
            if (ex is TimeoutException) return STATUS_IO_TIMEOUT;
            if (ex is WebException) return STATUS_NETWORK_UNREACHABLE;
            if (ex is OutOfMemoryException) return STATUS_NO_MEMORY;
            if ((ex.HResult & 0xFFFF0000L) == 0x80070000L)
                return NtStatusFromWin32((uint)(ex.HResult & 0xFFFF));
            if (ex is IOException) return STATUS_SHARING_VIOLATION;
            return STATUS_UNEXPECTED_IO_ERROR;
        }

        private static readonly char[] Invalid = { '\0', ':', '*', '?', '"', '<', '>', '|', '/', '\\' };

        private static bool ValidName(string name)
        {
            return !String.IsNullOrEmpty(name) && name.Length <= 255 && name != "." && name != ".."
                && name.IndexOfAny(Invalid) < 0;
        }

        private string Canonical(string name)
        {
            if (String.IsNullOrEmpty(name)) return "/";
            string path = name.Replace('\\', '/').TrimEnd('/');
            if (path.Length == 0) return "/";
            if (path[0] != '/') throw new ArgumentException();
            foreach (string part in path.Substring(1).Split('/'))
                if (!ValidName(part)) throw new ArgumentException();
            return View.Resolve(path);
        }

        private static string Leaf(string path) { return path.Substring(path.LastIndexOf('/') + 1); }
        private static string Parent(string path) { return path.Substring(0, Math.Max(1, path.LastIndexOf('/'))); }
        private static bool Protected(string path) { return path.LastIndexOf('/') <= 0 || WorkspaceView.Virtual(path); }
        private static ulong Blocks(ulong length) { return (length + 4095UL) & ~4095UL; }

        private Entry Lookup(string path)
        {
            if (path == "/") return new Entry { Path = "/", IsDir = true, Modified = mounted };
            if(WorkspaceView.Virtual(path))return View.Group(path);
            return storage.Stat(path);
        }

        private FileInfo Describe(Entry item)
        {
            ulong time = item.Modified.Year < 1602 ? 0UL : (ulong)item.Modified.ToFileTimeUtc();
            ulong length = item.IsDir ? 0UL : (ulong)Math.Max(0L, item.Size);
            return new FileInfo
            {
                FileSize = length, AllocationSize = Blocks(length),
                FileAttributes = (uint)(item.IsDir ? FileAttributes.Directory : FileAttributes.Archive) | (!item.IsDir && !storage.CanWrite(item.Path) ? (uint)FileAttributes.ReadOnly : 0u),
                LastWriteTime = time, ChangeTime = time, CreationTime = time, LastAccessTime = time
            };
        }

        private static bool DirectoryNode(Node n)
        {
            return (n.Info.FileAttributes & (uint)FileAttributes.Directory) != 0;
        }

        public override int GetSecurityByName(string name, out uint attributes, ref byte[] descriptor)
        {
            attributes = 0;
            Entry e = Lookup(Canonical(name));
            if (e == null) return STATUS_OBJECT_NAME_NOT_FOUND;
            attributes = Describe(e).FileAttributes;
            if (descriptor != null) descriptor = (byte[])security.Clone();
            return STATUS_SUCCESS;
        }

        public override int GetSecurity(object node, object handle, ref byte[] descriptor)
        {
            descriptor = (byte[])security.Clone();
            return STATUS_SUCCESS;
        }

        public override int SetSecurity(object node, object handle, AccessControlSections sections, byte[] descriptor)
        {
            return STATUS_NOT_SUPPORTED;
        }

        private int Attach(Entry entry, uint access, bool created,
            out object node, out object handle, out FileInfo info, out string normalized)
        {
            Node n;
            lock (nodes)
            {
                if (!nodes.TryGetValue(entry.Path, out n) || n.Deleted)
                {
                    n = new Node { Path = entry.Path, Info = Describe(entry),BaseTag=entry.ETag };
                    nodes.Add(n.Path, n);
                }
                lock (n)
                {
                    if (!n.Dirty && n.Writers == 0) n.Info = Describe(entry);
                    bool writer = !entry.IsDir && (created || (access & 6u) != 0);
                    if (writer) n.Writers++;
                    if (created && !entry.IsDir) n.Dirty = true;
                    n.Handles++;
                    node = n;
                    handle = new Handle { File = n, Writer = writer };
                    info = n.Info;
                    normalized = View.Show(n.Path).Replace('/', '\\');
                }
            }
            return STATUS_SUCCESS;
        }

        private bool updating;
        private int opening;
        // A successful reservation excludes new creates/opens until unmount or a failed handoff.
        public bool ReserveUpdate(){
            if(!System.Threading.Monitor.TryEnter(nodes))return false;
            try{
                if(updating||opening!=0||storage.Busy)return false;
                foreach(var n in nodes.Values)if(n.Handles!=0)return false;
                updating=true;
                return true;
            }finally{System.Threading.Monitor.Exit(nodes);}
        }
        public void ReleaseUpdate(){lock(nodes)updating=false;}

        public override int Create(string name, uint options, uint access, uint attributes,
            byte[] descriptor, ulong allocation, out object node, out object handle,
            out FileInfo info, out string normalized)
        {
            node=handle=null; info=new FileInfo(); normalized=null;
            lock(nodes){
                if(updating)return STATUS_SHARING_VIOLATION;
                opening++;
            }
            try{return CreateCore(name,options,access,attributes,descriptor,allocation,out node,out handle,out info,out normalized);}
            finally{lock(nodes)opening--;}
        }

        private int CreateCore(string name, uint options, uint access, uint attributes,
            byte[] descriptor, ulong allocation, out object node, out object handle,
            out FileInfo info, out string normalized)
        {
            node = handle = null; info = new FileInfo(); normalized = null;
            string path = Canonical(name);
            if (Protected(path) || !storage.CanWrite(path)) return STATUS_ACCESS_DENIED;
            Accessed();
            if (Lookup(path) != null) return STATUS_OBJECT_NAME_COLLISION;
            bool folder = (options & FILE_DIRECTORY_FILE) != 0;
            if (folder) storage.Mkdir(path);
            else storage.Create(path);
            // Allocation is only a reservation hint. Never materialize it as zeroes.
            return Attach(new Entry { Path = path, IsDir = folder, Modified = DateTime.UtcNow },
                access, true, out node, out handle, out info, out normalized);
        }

        public override int Open(string name, uint options, uint access,
            out object node, out object handle, out FileInfo info, out string normalized)
        {
            node=handle=null; info=new FileInfo(); normalized=null;
            lock(nodes){
                if(updating)return STATUS_SHARING_VIOLATION;
                opening++;
            }
            try{return OpenCore(name,options,access,out node,out handle,out info,out normalized);}
            finally{lock(nodes)opening--;}
        }

        private int OpenCore(string name, uint options, uint access,
            out object node, out object handle, out FileInfo info, out string normalized)
        {
            node = handle = null; info = new FileInfo(); normalized = null;
            Entry e = Lookup(Canonical(name));
            if (e == null) return STATUS_OBJECT_NAME_NOT_FOUND;
            if (!e.IsDir && (access & 6u)!=0 && !storage.CanWrite(e.Path)) return STATUS_ACCESS_DENIED;
            if (e.IsDir && (options & FILE_NON_DIRECTORY_FILE) != 0) return STATUS_FILE_IS_A_DIRECTORY;
            if (!e.IsDir && (options & FILE_DIRECTORY_FILE) != 0) return STATUS_NOT_A_DIRECTORY;
            if ((options & FILE_DELETE_ON_CLOSE) != 0)
            {
                if (Protected(e.Path)) return STATUS_ACCESS_DENIED;
                if (!storage.CanDelete(e.Path)) return STATUS_SHARING_VIOLATION;
            }
            if (!e.IsDir && (access & 7u) != 0) Accessed();
            return Attach(e, access, false, out node, out handle, out info, out normalized);
        }

        private static void Changed(Handle h, ulong size)
        {
            Node n = h.File;
            if (!h.Writer && !h.Cleaned) { h.Writer = true; n.Writers++; }
            n.Dirty = true;
            n.Info.FileSize = size;
            n.Info.AllocationSize = Blocks(size);
            n.Info.FileAttributes |= (uint)FileAttributes.Archive;
            n.Info.ChangeTime = n.Info.LastWriteTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        }

        public override int Overwrite(object node, object handle, uint attributes,
            bool replaceAttributes, ulong allocation, out FileInfo info)
        {
            return SetFileSize(node, handle, 0, false, out info);
        }

        public override int GetFileInfo(object node, object handle, out FileInfo info)
        {
            Node n = ((Handle)handle).File;
            lock (n) info = n.Info;
            return STATUS_SUCCESS;
        }

        public override int Flush(object node, object handle, out FileInfo info)
        {
            info = new FileInfo();
            if (handle == null)
            {
                List<Node> snapshot;
                lock (nodes) snapshot = new List<Node>(nodes.Values);
                foreach (Node file in snapshot)
                    lock (file)
                        if (file.Dirty && !file.Deleted) storage.Flush(file.Path);
                return STATUS_SUCCESS;
            }
            Node n = ((Handle)handle).File;
            lock (n)
            {
                if (n.Dirty && !n.Deleted) storage.Flush(n.Path);
                info = n.Info;
            }
            return STATUS_SUCCESS;
        }

        public override int SetBasicInfo(object node, object handle, uint attributes, ulong created,
            ulong accessed, ulong written, ulong changed, out FileInfo info)
        {
            // DAV owns durable timestamps and permissions. Accept Explorer's transient file hints.
            Node n = ((Handle)handle).File;
            lock (n)
            {
                if (attributes != UInt32.MaxValue && attributes != 0)
                {
                    uint durable = (uint)(DirectoryNode(n) ? FileAttributes.Directory : FileAttributes.Archive);
                    n.Info.FileAttributes = durable | (attributes & (uint)(FileAttributes.Hidden |
                        FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.NotContentIndexed));
                }
                if (created > 0) n.Info.CreationTime = created;
                if (accessed > 0) n.Info.LastAccessTime = accessed;
                if (written > 0) n.Info.LastWriteTime = written;
                if (changed > 0) n.Info.ChangeTime = changed;
                info = n.Info;
            }
            return STATUS_SUCCESS;
        }

        public override int SetFileSize(object node, object handle, ulong size, bool allocation, out FileInfo info)
        {
            var h = (Handle)handle;
            Node n = h.File;
            lock (n)
            {
                info = n.Info;
                if (n.Deleted) return STATUS_DELETE_PENDING;
                if (DirectoryNode(n)) return STATUS_FILE_IS_A_DIRECTORY;
                if (Protected(n.Path) || !storage.CanWrite(n.Path)) return STATUS_ACCESS_DENIED;
                if (size > Int64.MaxValue) return STATUS_FILE_TOO_LARGE;
                if (allocation && size >= n.Info.FileSize)
                {
                    n.Info.AllocationSize = Blocks(size);
                }
                else if (size != n.Info.FileSize || !allocation && size == 0)
                {
                    Accessed();
                    storage.Truncate(n.Path, (long)size, n.BaseTag);
                    Changed(h, size);
                }
                info = n.Info;
            }
            return STATUS_SUCCESS;
        }

        // Per-mount pool. A burst can borrow more buffers without blocking another
        // callback. Keep two small and four large buffers, regardless of thread count.
        internal sealed class IoPool
        {
            // Two slots per size class keep small Explorer requests off the large object heap.
            readonly byte[][] slots=new byte[8][];
            static int Bucket(uint count)
            {
                return count<=4096 ? 0 : count<=16384 ? 2 : count<=65536 ? 4 : 6;
            }
            internal byte[] Rent(uint count)
            {
                int start=Bucket(count);
                for(int i=start;i<start+2;i++)
                {
                    var buffer=System.Threading.Interlocked.Exchange(ref slots[i],null);
                    if(buffer!=null)return buffer;
                }
                return new byte[start==0 ? 4096 : start==2 ? 16384 : start==4 ? 65536 : 131072];
            }
            internal void Return(byte[] buffer)
            {
                int start=Bucket((uint)buffer.Length);
                for(int i=start;i<start+2;i++)
                    if(System.Threading.Interlocked.CompareExchange(ref slots[i],buffer,null)==null)return;
            }
            internal void Trim()
            {
                for(int i=0;i<slots.Length;i++)
                    System.Threading.Interlocked.Exchange(ref slots[i],null);
            }
        }
        internal readonly IoPool Buffers=new IoPool();

        public override int Read(object node, object handle, IntPtr target, ulong offset, uint length, out uint transferred)
        {
            transferred = 0;
            Node n = ((Handle)handle).File;
            uint wanted;
            string path;
            lock (n)
            {
                if (n.Deleted) return STATUS_DELETE_PENDING;
                if (DirectoryNode(n)) return STATUS_FILE_IS_A_DIRECTORY;
                if (length == 0) return STATUS_SUCCESS;
                if (offset >= n.Info.FileSize) return STATUS_END_OF_FILE;
                wanted = (uint)Math.Min((ulong)length, n.Info.FileSize - offset);
                path = n.Path;
            }
            // Independent HTTP ranges can now run concurrently in Storage.
            Accessed();
            byte[] buffer = Buffers.Rent(wanted);
            try
            {
                while (transferred < wanted)
                {
                    int take = (int)Math.Min(wanted - transferred, (uint)buffer.Length);
                    int got = storage.Read(path, (long)(offset + transferred), buffer, take);
                    if (got < 0 || got > take) return STATUS_UNEXPECTED_IO_ERROR;
                    if (got == 0) return transferred == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
                    Marshal.Copy(buffer, 0, target, got);
                    target = IntPtr.Add(target, got);
                    transferred += (uint)got;
                }
            }
            finally { Buffers.Return(buffer); }
            return STATUS_SUCCESS;
        }

        public override int Write(object node, object handle, IntPtr source, ulong offset, uint length,
            bool append, bool constrained, out uint transferred, out FileInfo info)
        {
            transferred = 0;
            var h = (Handle)handle;
            Node n = h.File;
            lock (n)
            {
                info = n.Info;
                if (n.Deleted) return STATUS_DELETE_PENDING;
                if (DirectoryNode(n)) return STATUS_FILE_IS_A_DIRECTORY;
                if (Protected(n.Path) || !storage.CanWrite(n.Path)) return STATUS_ACCESS_DENIED;
                if (append) offset = n.Info.FileSize;
                if (constrained)
                {
                    if (offset >= n.Info.FileSize) return STATUS_SUCCESS;
                    length = (uint)Math.Min((ulong)length, n.Info.FileSize - offset);
                }
                if (offset > (ulong)Int64.MaxValue - length) return STATUS_FILE_TOO_LARGE;
                Accessed();
                byte[] buffer = Buffers.Rent(length);
                try
                {
                    while (transferred < length)
                    {
                        int take = (int)Math.Min(length - transferred, (uint)buffer.Length);
                        Marshal.Copy(source, buffer, 0, take);
                        storage.Write(n.Path, (long)(offset + transferred), buffer, take, n.BaseTag);
                        transferred += (uint)take;
                        source = IntPtr.Add(source, take);
                        Changed(h, Math.Max(n.Info.FileSize, offset + transferred));
                    }
                }
                finally { Buffers.Return(buffer); }
                info = n.Info;
                return STATUS_SUCCESS;
            }
        }

        public override int CanDelete(object node, object handle, string name)
        {
            Node n = ((Handle)handle).File;
            lock (n)
            {
                if (Protected(n.Path)) return STATUS_CANNOT_DELETE;
                if (!storage.CanDelete(n.Path)) return STATUS_SHARING_VIOLATION;
                if (DirectoryNode(n) && storage.List(n.Path).Count > 0) return STATUS_DIRECTORY_NOT_EMPTY;
                return STATUS_SUCCESS;
            }
        }

        private void Commit(Node n)
        {
            if (n.Dirty && !n.Deleted)
            {
                storage.Commit(n.Path);
                n.Dirty = false;
            }
        }

        public override void Cleanup(object node, object handle, string name, uint flags)
        {
            var h = (Handle)handle;
            Node n = h.File;
            lock (n)
            {
                if (h.Cleaned) return;
                h.Cleaned = true;
                if (h.Writer) n.Writers--;
                try
                {
                    if ((flags & CleanupDelete) != 0 && !n.Deleted)
                    {
                        if (Protected(n.Path)) throw new UnauthorizedAccessException();
                        Accessed();
                        if (DirectoryNode(n) && storage.List(n.Path).Count != 0)
                            throw new IOException();
                        storage.Delete(n.Path);
                        n.Deleted = true;
                        n.Dirty = false;
                    }
                    else if (n.Writers == 0) Commit(n);
                }
                catch (Exception ex)
                {
                    // Cleanup has no NTSTATUS return. Preserve the staged data and surface the error.
                    lastError = ((flags & CleanupDelete) != 0 ? Lang.T("Не удалось удалить объект", "Could not delete item") :
                        Lang.T("Не удалось поставить файл в очередь отправки", "Could not queue upload")) +
                        " (0x" + ExceptionHandler(ex).ToString("X8") + ").";
                }
            }
        }

        public override void Close(object node, object handle)
        {
            var h = (Handle)handle;
            Node n = h.File;
            if (!h.Cleaned) Cleanup(node, handle, null, 0);
            lock (nodes)
            lock (n)
            {
                // Memory-mapped I/O can arrive between Cleanup and Close.
                if (n.Writers == 0 && n.Dirty)
                {
                    try { Commit(n); }
                    catch (Exception) { lastError = Lang.T("Не удалось завершить отправку. Сохраните локальный кэш.", "Could not finish upload. Keep the local cache."); }
                }
                Node current;
                if (--n.Handles == 0 && nodes.TryGetValue(n.Path, out current) && current == n)
                    nodes.Remove(n.Path);
            }
        }

        public override int Rename(object node, object handle, string oldName, string newName, bool replace)
        {
            Node n = ((Handle)handle).File;
            string dest = Canonical(newName);
            lock (nodes)
            lock (n)
            {
                string src = n.Path;
                if (Protected(src) || Protected(dest)) return STATUS_ACCESS_DENIED;
                if (src == dest) return STATUS_SUCCESS;
                Accessed();
                if (dest.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase)) return STATUS_INVALID_PARAMETER;
                Node other;
                if (nodes.TryGetValue(dest, out other) && other != n && !other.Deleted)
                    return replace ? STATUS_SHARING_VIOLATION : STATUS_OBJECT_NAME_COLLISION;
                if (!replace && !String.Equals(src, dest, StringComparison.OrdinalIgnoreCase) && Lookup(dest) != null)
                    return STATUS_OBJECT_NAME_COLLISION;
                Commit(n);
                dest=storage.Move(src, dest, replace);
                var changed = new List<Node>();
                foreach (var item in nodes.Values)
                    if (item == n || item.Path.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase))
                        changed.Add(item);
                foreach (var item in changed)
                {
                    lock (item)
                    {
                        nodes.Remove(item.Path);
                        item.Path = dest + item.Path.Substring(src.Length);
                        nodes[item.Path] = item;
                    }
                }
                return STATUS_SUCCESS;
            }
        }

        public override int GetDirInfoByName(object node, object handle, string name,
            out string normalized, out FileInfo info)
        {
            normalized = null;
            info = new FileInfo();
            Node n = ((Handle)handle).File;
            if (!DirectoryNode(n)) return STATUS_NOT_A_DIRECTORY;
            if (name == "." || name == "..")
            {
                normalized = name;
                Entry parent = name == "." ? null : ParentEntry(n.Path);
                info = parent == null ? n.Info : Describe(parent);
                return STATUS_SUCCESS;
            }
            if (!ValidName(name)) return STATUS_OBJECT_NAME_INVALID;
            var v=View;
            Entry e = Lookup(v.Resolve(v.Show(n.Path).TrimEnd('/') + "/" + name));
            if (e == null) return STATUS_OBJECT_NAME_NOT_FOUND;
            normalized = Leaf(v.Show(e.Path));
            info = Describe(e);
            return STATUS_SUCCESS;
        }

        private DirectoryPage Snapshot(Node n, string marker)
        {
            var page = new DirectoryPage();
            string path = n.Path;
            if (path != "/")
            {
                page.Folder = n.Info;
                page.Add(".", null, marker);
                page.Add("..", ParentEntry(path), marker);
            }
            var view=View;
            bool grouped = path == "/" || WorkspaceView.Virtual(path);
            string parent = grouped ? view.Show(path) : path;
            foreach (Entry e in view.List(path,storage))
            {
                string shown = grouped ? view.Show(e.Path) : e.Path;
                int slash = shown.LastIndexOf('/');
                if (slash < 0 || Math.Max(1, slash) != parent.Length ||
                    !shown.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) continue;
                string name = shown.Substring(slash + 1);
                if (ValidName(name)) page.Add(name, e, marker);
            }
            page.Items.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key));
            return page;
        }

        public override bool ReadDirectoryEntry(object node, object handle, string pattern, string marker,
            ref object context, out string name, out FileInfo info)
        {
            // WinFsp applies the actual NT wildcard pattern. Keep a stable order within each request.
            var page = context as DirectoryPage;
            if (page == null)
            {
                Accessed();
                page = Snapshot(((Handle)handle).File, marker);
                context = page;
            }
            if (page.Next >= page.Items.Count)
            {
                name = null; info = new FileInfo();
                return false;
            }
            var item = page.Items[page.Next++];
            name = item.Key;
            info = item.Value == null ? page.Folder : Describe(item.Value);
            return true;
        }
    }
}
