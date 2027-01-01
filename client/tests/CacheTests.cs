using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text;

namespace SpaceDrive
{
    internal sealed partial class OfflineStore
    {
        internal void ReduceForTest(long size) { lock(gate) TrimPages(size); }
        internal void PressureForTest(long size) { lock(gate) TrimForPressure(size); }
        internal void CheckIndex()
        {
            long baseline=GC.GetTotalMemory(true);
            for(int i=0;i<8192;i++)
            {
                var b=new Block {
                    Id=Guid.ParseExact(i.ToString("x32"),"N"), Path="/Shared/Camera/Season_02/Source/Videos/Day_003/Take-"+(i%4)+".mp4",
                    Tag="\""+(i%4).ToString("x24")+"\"", Mount=new string('\n',2), Hash=new byte[32],
                    Size=1L<<30, Length=PageSize, Offset=(long)(i/4)*PageSize
                };
                IndexPage(b,true);
            }
            long retained=GC.GetTotalMemory(true)-baseline;
            if(pages.Count!=8192 || pageCounts.Count!=4 || pageBytes!=4L<<30)
                throw new Exception("incomplete page index");
            if (PageName(lru.Last.Value.Id) != "page-" + 8191.ToString("x32") + ".bin")
                throw new Exception("legacy page filename changed");
            var sample=lru.First.Value;
            if (!HasPage(sample.Path.ToUpperInvariant(),sample.Offset) || HasPage(sample.Path,1L<<32))
                throw new Exception("page key lost case folding or high offset bits");
            foreach(var b in lru)
            {
                var series=pageCounts[b.Path];
                if (!ReferenceEquals(series.Path,b.Path) || !ReferenceEquals(series.Tag,b.Tag) ||
                    !ReferenceEquals(series.Mount,b.Mount)) throw new Exception("repeated page metadata retained");
            }
            Console.WriteLine("OK 8192 metadata entries, four files, managed heap delta {0:N1} KiB",retained/1024.0);
        }
    }

    internal sealed partial class Storage
    {
        internal void CheckIdleQueue()
        {
            lock(gate)
            {
                var old = pending;
                for (int i=0; i<4096; i++)
                    pending.Add("/Shared/Test-" + i, new Pending());
                UpdateStatus();
                if (EnterEco() || !ReferenceEquals(old,pending) || pending.Count!=4096)
                    throw new Exception("Active queue lost on idle transition");
                pending.Clear();
                UpdateStatus();
                if (!EnterEco() || ReferenceEquals(old,pending) || pending.Count!=0 ||
                    !pending.Comparer.Equals("/shared/test","/Shared/Test"))
                    throw new Exception("Large queue not released safely");
                var trimmed = pending;
                if (!EnterEco() || !ReferenceEquals(trimmed,pending))
                    throw new Exception("Small queue reallocated on idle recheck");
                LeaveEco();
                Console.WriteLine("OK drained queue capacity released after 4096 pending entries");
            }
        }
        internal bool PrefetchDone { get { lock(gate) return !readingAhead; } }
        internal int Heads { get { lock(gate) return imageHeads.Count; } }
        internal int RetainedPageBytes
        {
            get
            {
                lock (gate)
                    return pages.Concat(imageHeads).Concat(sparePages)
                        .Where(p => p != null).Sum(p => p.Bytes.Length);
            }
        }
    }

    internal static class CacheTests
    {
        const string Photo = "/Shared/Album/Day/a.jpg";
        private static readonly FolderQuota[] Grants = {
            new FolderQuota { name="Shared", role="write" },
            new FolderQuota { name="Other", role="read" }
        };

        static void Check(bool ok,string label)
        {
            if (!ok) throw new Exception(label);
        }
        static void Refused(Action work)
        {
            try { work(); } catch(IOException) { return; }
            throw new Exception("expected rejection");
        }
        static void Wait(OfflineStore cache)
        {
            Check(SpinWait.SpinUntil(()=>!cache.Busy, 8000), "worker blocked");
        }
        static string Read(Storage s)
        {
            var b = new byte[2];
            s.Refresh();
            Check(s.Read(Photo,0,b,2)==2, "short read");
            return Encoding.ASCII.GetString(b);
        }
        static Entry EntryFor(string id)
        {
            return new Entry { Path="/Other/"+id, Size=(6L<<30), ETag="\"1\"" };
        }
        const long Offset = (5L<<30);
        static void Warm(OfflineStore cache, string id)
        {
            var e=EntryFor(id);
            byte[] data={41,42};
            bool admit;
            if (cache.TryPage(e,Offset,data,2,out admit)) return;
            Check(!cache.TryPage(e,Offset,data,2,out admit) && admit, "not admitted "+id);
            cache.KeepPage(e,Offset,data,2);
        }
        static bool Hit(OfflineStore cache,string id)
        {
            byte[] data = new byte[2];
            bool admit;
            if (!cache.TryPage(EntryFor(id), Offset, data,2,out admit)) return false;
            Check(data[0]==41 && data[1]==42,"cached data differs");
            return true;
        }

        static void Playback(string spool)
        {
            const string movie="/Shared/play.mp4",cover="/Shared/cover.jpg";
            const int chunk=512*1024;
            using(var server=new Fixture { Media=true })
            {
                var dav=new Dav(server.Port);
                using(var cache=new OfflineStore(spool,dav))
                using(var storage=new Storage(dav,spool,cache))
                {
                    cache.Authorize(Grants);
                    storage.ChangedFolders(Grants);
                    storage.CheckIdleQueue();
                    byte[] data=new byte[chunk];
                    Check(storage.Read(cover,0,data,1024)==1024 && server.LastLength==65536,"large thumbnail fetch");
                    Check(storage.Read(cover,1024,data,1024)==1024 && server.Gets==1 && storage.Heads==1,"thumbnail miss");
                    Check(storage.Read(movie,0,data,65536)==65536 && server.Gets==2 && storage.PrefetchDone,"one probe started prefetch");
                    Check(storage.Read(movie,65536,data,65536)==65536,"playback");
                    Check(SpinWait.SpinUntil(()=>storage.PrefetchDone,5000) && server.Gets==3 &&
                        server.LastOffset==chunk && server.LastLength==chunk,"missing sequential prefetch");
                    Check(storage.Read(movie,chunk,data,8)==8 && data[0]=='b' && server.Gets==3,"unused prefetch");
                    Check(storage.Read(movie,8L*chunk,data,8)==8 && data[0]=='i' && server.Gets==4 && storage.PrefetchDone,"seek overfetch");
                    Check(storage.Read(cover,0,data,1024)==1024 && server.Gets==4 && cache.AutoBytes==0,"video evicted thumbnail or polluted disk");
                    int retained = storage.RetainedPageBytes;
                    Check(retained >= chunk && SpinWait.SpinUntil(storage.EnterEco,2000), "idle Eco entry");
                    Check(storage.RetainedPageBytes == 0, "Eco retained read buffers");
                    Console.WriteLine("OK Eco released {0} KiB in RAM pages and image headers", retained / 1024);
                    Check(storage.Read(movie, 0, data, 65536) == 65536 &&
                        storage.Read(movie, 65536, data, 65536) == 65536 &&
                        storage.PrefetchDone && storage.RetainedPageBytes == 0 && server.Gets == 6,
                        "background reads prefetched or retained pages");
                    storage.LeaveEco();
                    storage.Refresh();
                    Check(storage.Heads==0,"header invalidation");
                    cache.SetDataSaver(true);
                    int before=server.Gets;
                    for(int i=0;i<32;i++)
                        Check(storage.Read(movie,i*4096,data,4096)==4096,"metered reads");
                    Check(server.Gets==before+2 && server.LastLength==65536 && storage.PrefetchDone,
                        "metered range size, coalescing or speculation");
                    Check(storage.Read(movie,chunk+1,data,128*1024)==128*1024 && server.Gets==before+3 &&
                        server.LastLength==3*65536,"unaligned metered read not coalesced");
                    cache.SetDataSaver(false);
                    storage.Refresh();
                    cache.BeginRead();
                    try
                    {
                        before=server.Gets;
                        storage.Read(movie,0,data,65536);
                        storage.Read(movie,65536,data,65536);
                        Check(SpinWait.SpinUntil(()=>storage.PrefetchDone,5000) && server.Gets==before+1,
                            "prefetch started during another interactive read");
                    }
                    finally { cache.EndRead(); }
                    storage.Refresh();
                    storage.Read(movie,0,data,65536);
                    server.Version++;
                    storage.Read(movie,65536,data,65536);
                    Check(SpinWait.SpinUntil(()=>storage.PrefetchDone,5000),"ETag worker stalled");
                    Refused(()=>storage.Read(movie,chunk,data,8));
                    storage.Refresh();
                    Check(storage.Read(movie,chunk,data,8)==8 && data[0]=='b',"reopen after changed ETag");
                    cache.SetDataSaver(true);
                    storage.ReadLan=delegate {
                        Check(!storage.EnterEco(), "Eco started during an active read");
                        storage.ChangedFolders(new[]{new FolderQuota{name="Shared",role="write"}});
                        return false;
                    };
                    Check(storage.Read(movie,2L*chunk,data,8)==8,"heartbeat cancelled a valid read");
                    storage.ReadLan=delegate {
                        storage.ChangedFolders(new FolderQuota[0]);
                        return false;
                    };
                    try { storage.Read(cover,0,data,8); throw new Exception("in-flight read survived revocation"); }
                    catch(UnauthorizedAccessException) { }
                    Check(storage.Heads==0,"heads survived revocation");
                }
                using(var cache=new OfflineStore(spool,dav))
                    Check(cache.DataSaver,"metered setting lost");
                Console.WriteLine("OK video prefetch, seek, ETag rejection, isolated image headers, coalescing and metered restart");
            }
        }

        static void Main()
        {
            string root=AppDomain.CurrentDomain.BaseDirectory;
            using (var index=new OfflineStore(Path.Combine(root,"page-index"),null)) index.CheckIndex();
            Playback(Path.Combine(root,"playback"));
            string spool = Directory.CreateDirectory(Path.Combine(root,"account")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(root,"other-drive")).FullName;
            string queue = Path.Combine(spool,"keep.queue");
            string old=spool+".offline";
            using (var server = new Fixture())
            {
                var dav = new Dav(server.Port);
                string legacy = Path.Combine(root,"legacy");
                using(var cache=new OfflineStore(legacy,dav))
                {
                    cache.Authorize(Grants);
                    cache.Pin("/Shared/Album");
                    Wait(cache);
                    Warm(cache,"old");
                }
                var current=new[] {
                    new FolderQuota { id="one", name="Shared", role="write" },
                    new FolderQuota { id="two", name="Other", role="read" }
                };
                using(var cache=new OfflineStore(legacy,dav))
                {
                    cache.Authorize(current);
                    Wait(cache);
                    Check(cache.CacheState(Photo)==1 && Hit(cache,"old"),"old cache dropped during upgrade");
                }
                using(var cache=new OfflineStore(legacy,dav))
                {
                    current[0].id="three";
                    current[1].id="four";
                    cache.Authorize(current,false,false);
                    Check(cache.Pins.Length==0 && !Hit(cache,"old"),"old cache of renamed roots reused");
                }
                Console.WriteLine("OK legacy cache migration, pin and page isolation by folder ID");
                server.Gets=0;
                using (var cache = new OfflineStore(spool,dav))
                using (var storage = new Storage(dav,spool,cache))
                {
                    cache.Authorize(Grants);
                    storage.ChangedFolders(Grants);
                    Check(Read(storage)=="v1" && server.Gets==1 && cache.AutoBytes==0,"first read polluted SSD");
                    Check(Read(storage)=="v1" && server.Gets==2 && cache.AutoBytes==2,"second read not cached");
                    Check(Read(storage)=="v1" && server.Gets==2,"third read missed disk");
                    var only=Directory.GetFiles(old,"page-*.bin").Single();
                    File.WriteAllText(only,"xx");
                    Check(Read(storage)=="v1" && server.Gets==3,"corrupt data hit");
                    server.Version=2;
                    Check(Read(storage)=="v2" && server.Gets==4,"stale version");
                    bool verified;
                    Refused(()=>dav.ReadVersioned(Photo,0,new byte[2],2,"\"1\"",out verified));
                    cache.SetAutomatic("/Shared",false);
                    Check(!cache.Automatic("/Shared/Album") && cache.AutoBytes==0,"cloud inherited");
                    Check(Read(storage)=="v2" && Read(storage)=="v2" && cache.AutoBytes==0,"read cached in cloud mode");
                    cache.SetAutomatic("/Shared/Album/Day",true);
                    Check(cache.Automatic("/Shared/Album/Day") && !cache.Automatic("/Shared/Album"),"nested override");
                    int before=server.Gets;
                    Check(Read(storage)=="v2" && cache.AutoBytes==0,"cold admission");
                    Check(storage.Read(Photo,0,new byte[2],2)==2 && cache.AutoBytes==2 && server.Gets==before+1,
                        "RAM hit did not promote the second read");
                    cache.ClearAutomatic();
                    Console.WriteLine("OK real DAV repeated reads, digest, ETag race and nested policy");
                    Warm(cache,"a"); Warm(cache,"b"); Warm(cache,"c");
                    Check(Hit(cache,"a"),"4+ GiB hit");
                    Check(cache.CacheState("/Other/a")==2,"cached file state");
                    cache.ReduceForTest(4);
                    Check(!Hit(cache,"b") && Hit(cache,"a") && Hit(cache,"c") && cache.AutoBytes==4,"LRU order");
                    Check(cache.CacheState("/Other/b")==0,"evicted file state");
                    Console.WriteLine("OK LRU and 64-bit offsets");
                }
                File.WriteAllText(queue,"pending");
                string location;
                using (var cache = new OfflineStore(spool,dav))
                {
                    cache.Authorize(Grants);
                    Check(Hit(cache,"a") && cache.Automatic("/Shared/Album/Day") && !cache.Automatic("/Shared"), "restart failed");
                    cache.Pin("/Shared/Album");
                    Wait(cache);
                    cache.Pin("/Other/Folder");
                    Wait(cache);
                    int before=server.Requests;
                    cache.Authorize(Grants,false,false);
                    cache.RequestSyncIfPinned(new[]{"/Shared/Album2","/Other/Elsewhere","/Shared/Else"});
                    Wait(cache);
                    Check(server.Requests==before,"unrelated event forced rescan");
                    server.Version=3;
                    cache.RequestSyncIfPinned(new[]{"/Shared/Album/Day/a.jpg"});
                    Wait(cache);
                    Check(server.Requests==before+5,"unexpected directories rescanned");
                    cache.RequestSyncIfPinned(new[]{"/Other/"});
                    Wait(cache);
                    Check(server.Requests==before+6,"ancestor event skipped");
                    cache.Unpin("/Other/Folder");
                    Console.WriteLine("OK targeted sync skips unrelated pins and accepts parent and descendant events");
                    Check(cache.PinStatus("/Shared/Album")=="Готово",cache.Status);
                    Check(cache.CacheState(Photo)==1,"pin state");
                    Refused(()=>cache.SetAutomatic("/Shared/Album/Day",false));
                    Refused(()=>cache.FreeSpace("/Shared/Album/Day"));
                    File.WriteAllText(Path.Combine(old,"unrelated.txt"),"untouched");
                    Refused(()=>cache.MoveCache(spool,null));
                    Refused(()=>cache.MoveCache(old,null));
                    Refused(()=>cache.MoveCache(target,(done,total)=>{throw new IOException("test interruption");}));
                    Check(Hit(cache,"a") && cache.Location==old,"failed move touched source");
                    cache.MoveCache(target,null);
                    location=cache.Location;
                    Check(location.StartsWith(target) && Hit(cache,"a"),"relocated hot pages missing");
                    Check(File.Exists(Path.Combine(old,"unrelated.txt")) && !File.Exists(Path.Combine(old,"index.json")),"cleanup incorrect");
                    Check(File.ReadAllText(queue)=="pending","moved upload queue");
                }
                using (var cache = new OfflineStore(spool,dav))
                {
                    var bytes=new byte[2];
                    Check(location==cache.Location && cache.Read(Photo,0,bytes,2)==2 && bytes[1]=='3',"relocated pin inaccessible offline");
                    Check(!Hit(cache,"a"), "disk hit without server authorization");
                    cache.Authorize(Grants);
                    Wait(cache);
                    Check(Hit(cache,"a"),"relocated pages not persisted");
                    cache.PressureForTest(512L<<20);
                    Check(Hit(cache,"a"),"premature low-space trim");
                    cache.PressureForTest(500L<<20);
                    Check(cache.AutoBytes==0 && cache.CacheState(Photo)==1 && cache.Read(Photo,0,bytes,2)==2 &&
                        File.ReadAllText(queue)=="pending","pressure trim damaged pin or spool");
                    Warm(cache,"a");
                    cache.Authorize(new[]{Grants[0]});
                    Wait(cache);
                    Check(!Hit(cache,"a") && cache.AutoBytes==0,"revocation did not purge");
                    cache.FreeSpace("/Shared");
                    Check(cache.Pins.Length==0 && cache.UsedBytes==0,"nested free");
                    cache.Authorize(Grants);
                    Warm(cache,"d");
                    cache.SetAutomatic("/",false);
                    Check(!Hit(cache,"d") && cache.AutoBytes==0 && cache.Automatic("/Shared/Album/Day"),"global off lost per-folder override");
                    cache.SetAutomatic("/",true);
                    Warm(cache,"e");
                    cache.RevokeAll();
                    Check(cache.UsedBytes==0 && !Hit(cache,"e"), "all grants revoked");
                }
                Console.WriteLine("OK interrupted move, relocated pins and pages after restart, revoke and independent queue");
            }
        }
    }
}
