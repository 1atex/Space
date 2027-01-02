using System;
using System.Collections.Generic;
using System.Threading;
namespace SpaceDrive {
    internal sealed partial class Storage {
        long version;
        DateTime lastPageRead;
        private volatile bool eco;
        private int activeReads;

        internal bool EnterEco()
        {
            if (!Monitor.TryEnter(gate)) return false;
            try
            {
                if (stopping || Busy || Volatile.Read(ref activeReads) != 0 || fetchingDirectories.Count != 0)
                    return false;
                eco = true;
                // .NET Framework keeps a drained dictionary's peak capacity.
                if (largeQueue && pending.Count == 0)
                {
                    pending = new Dictionary<string, Pending>(Names);
                    largeQueue = false;
                }
                if (lastQueue.Length != 0) lastQueue = new string[0];
                TrimReadCache(DateTime.MaxValue);
                return true;
            }
            finally { Monitor.Exit(gate); }
        }

        internal void LeaveEco()
        {
            if (eco) eco = false;
        }

        public void TrimIdle()
        {
            if (Local != null) Local.CheckVolume(eco);
            if (eco) return;
            if (!Monitor.TryEnter(gate)) return;
            try
            {
                if (!stopping && !Busy && Volatile.Read(ref activeReads) == 0)
                    TrimReadCache(DateTime.UtcNow.AddSeconds(-25));
            }
            finally { Monitor.Exit(gate); }
        }

        private void TrimReadCache(DateTime cutoff)
        {
            if (lastPageRead < cutoff) ClearReads();
            // Keep folder names for Explorer notifications, release the child indexes.
            foreach (Listing list in directories.Values)
            {
                if (list.Until >= cutoff) continue;
                list.Until = DateTime.MinValue;
                list.Children = null;
            }
        }
        volatile FolderQuota[] policy;
        // A regular heartbeat replaces the quota objects every few minutes.
        // In-flight reads remain valid for the same mount but never cross
        // into a different workspace that reused its visible name.
        private readonly Dictionary<string,FolderQuota> grants = new Dictionary<string,FolderQuota>(Names);
        private FolderQuota ReadGrant(string path)
        {
            if(policy==null)return null;
            int slash=path.IndexOf('/',1);
            FolderQuota grant;
            if(!grants.TryGetValue(slash<0?path.Substring(1):path.Substring(1,slash-1),out grant))
                throw new UnauthorizedAccessException(path);
            return grant;
        }

        private void ValidateGrant(string path,FolderQuota original)
        {
            Check();
            if(Offline)throw new System.IO.IOException(Lang.T("Откройте сохранённую копию заново.", "Reopen the saved copy."));
            if(original==null && policy==null)return;
            FolderQuota current;
            if(original==null || !grants.TryGetValue(original.name,out current) ||
               !OfflineStore.SameMount(original,current))
                throw new UnauthorizedAccessException(path);
        }
        private string RootId(string path)
        {
            FolderQuota grant=ReadGrant(path);
            return grant==null ? null : grant.id;
        }
        internal void RefreshPaths(string[] paths) {
            lock(gate){
                if(stopping||Offline)return;
                foreach(string path in paths)Invalidate(path);
            }
        }
        readonly HashSet<string> fetchingDirectories=new HashSet<string>(Names);
        readonly SemaphoreSlim directorySlots=new SemaphoreSlim(6);
        public bool CanWrite(string path) {
            if(Offline) {
                // Finish an already accepted local write if the network was
                // lost mid-copy. No new files can be opened for writing.
                lock(gate){
                    Pending active;
                    return pending.TryGetValue(path,out active) && active.Stream!=null;
                }
            }
            var folders=policy;
            if(folders==null || path=="/")return true;
            int slash=path.IndexOf('/',1);
            string top=slash<0?path.Substring(1):path.Substring(1,slash-1);
            foreach(var f in folders)if(Names.Equals(top,f.name))return f.role=="write";
            return false;
        }
        public string[] ChangedFolders(FolderQuota[] folders, bool disconnected = false) {
            lock(gate){
                var dirs=new List<string>(directories.Keys);
                if(!directories.ContainsKey("/"))dirs.Add("/");
                policy=folders;
                Offline=disconnected;
                if(!disconnected)wake.Set();
                version++;
                grants.Clear();
                if(folders!=null)foreach(var folder in folders)grants[folder.name]=folder;
                if(!disconnected)foreach(var job in pending.Values){
                    FolderQuota grant;
                    string root = job.Path.Substring(1,job.Path.IndexOf('/',1)-1);
                    bool writable = grants.TryGetValue(root,out grant) && grant.role=="write";
                    // Pre-0.15 markers only stored the path. Bind a matching grant
                    // in memory now and persist it at the next journal checkpoint.
                    if(writable && job.RootId==null)job.RootId=grant.id;
                    job.AccessError = folders==null || (writable && grant.id==job.RootId)
                        ? null : Lang.T("Нет доступа на запись. Передача сохранена на ПК: ",
                                        "Write access lost. Transfer kept on this PC: ")+job.Path;
                }
                directories.Clear();ClearReads();totals.Clear();
                UpdateStatus();
                return dirs.ToArray();
            }
        }
        internal bool LoseConnection() {
            if(Local==null)return false;
            lock(gate){
                if(Offline)return true;
                var roots=Local.Folders;
                if(roots.Length==0)return false;
                Local.Disconnect();
                ChangedFolders(roots,true);
                if(OnDisconnected!=null)OnDisconnected(roots);
                return true;
            }
        }
        List<Entry> FetchDirectory(string path) {
            if(!Offline){
                try{return dav.List(path);}
                catch(DavException e){
                    if(!TransportFailure(e)||!LoseConnection())throw;
                }
            }
            var data=Local.List(path);
            if(data==null)throw new System.IO.DirectoryNotFoundException(path);
            return data;
        }
        internal static bool TransportFailure(DavException e) {
            if(e.Code==502||e.Code==503||e.Code==504)return true;
            if(e.Code!=0)return false;
            var err=e.InnerException as System.Net.WebException;
            return err==null || (err.Status!=System.Net.WebExceptionStatus.TrustFailure &&
                err.Status!=System.Net.WebExceptionStatus.SecureChannelFailure);
        }
        // One in-flight listing per folder. Never hold the namespace lock while waiting for the network.
        // Changes to the namespace invalidate results obtained against an older snapshot.
        void Warm(string dir) {
            long seen;
            lock(gate){
                for(;;){
                    Check();
                    Listing list;
                    if(directories.TryGetValue(dir,out list)&&list.Until>DateTime.UtcNow)return;
                    if(fetchingDirectories.Add(dir))break;
                    Monitor.Wait(gate,1000);
                }
                seen=version;
            }
            try{
                directorySlots.Wait();
                List<Entry> data;
                try{data=FetchDirectory(dir);}
                catch(DavException e){if(e.Code==404)return;throw;}
                finally{directorySlots.Release();}
                lock(gate){if(!stopping&&version==seen)Remember(dir,data);}
            }finally{
                lock(gate){fetchingDirectories.Remove(dir);Monitor.PulseAll(gate);}
            }
        }
    }
}
