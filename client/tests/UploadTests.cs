using System;
using System.IO;
using System.Threading;
using System.Collections.Generic;
using System.Linq;

namespace SpaceDrive {
    internal class Entry {public string ETag, Path; public DateTime Modified; public bool IsDir; public long Size;}
    internal class FolderQuota { public string id, name, role, workspaceId, workspaceName, kind, personalUser; public long usedBytes,quotaBytes; }
    internal class DavException:IOException {public int Code;}
    internal class Dav {
        public FolderQuota[] Managed;
        public int FileCount;
        public readonly MemoryStream Server = new MemoryStream();
        public volatile bool Legacy, FailRead, LoseAck;
        public bool Delta, LoseReuseAck;
        public byte[] BaseBytes;
        public int Probes, Reused;
        public string FailOnce;
        public readonly List<string> LegacyPaths=new List<string>();
        public string OldTag,ExpectedTag,Alternate;
        public volatile int Starts, Chunks, Finishes, Published, Reads, Cancels;
        string key;
        public long FirstOffset = -1;
        public readonly ManualResetEvent ChunkStarted=new ManualResetEvent(false), ChunkContinue=new ManualResetEvent(true);
        public List<Entry> List(string path) {
            var list = new List<Entry>();
            if(Managed!=null&&path=="/"){foreach(var folder in Managed)list.Add(new Entry{Path="/"+folder.name,IsDir=true});return list;}
            if(path=="/")list.Add(new Entry {Path="/Test", IsDir=true});
            if(path=="/Test" && Published!=0)list.Add(new Entry {Path="/Test/file",Size=Server.Length});
            if(path=="/Test" && Published==0&&OldTag!=null)list.Add(new Entry{Path="/Test/file",Size=3,ETag=OldTag});
            if(path=="/Test")list.Add(new Entry{Path="/Test/large",Size=5L*1024*1024*1024+777});
            if(path=="/Test")for(int i=0;i<FileCount;i++)
                list.Add(new Entry { Path="/Test/file"+i.ToString("D5"), Size=i });
            return list;
        }
        public void Delete(string path) { throw new Exception(); }
        public void Move(string oldP,string path,bool replace,string baseTag=null) { throw new Exception(); }
        public void Mkdir(string path) { throw new Exception(); }
        public readonly HashSet<byte[]> Buffers = new HashSet<byte[]>();
        public int ReadVersioned(string path,long offset,byte[] buffer,int count,string expected,out bool verified) {
            verified=false;
            return Read(path,offset,buffer,count);
        }
        public int Read(string path,long offset,byte[] buffer,int count) {
            lock(Buffers){Buffers.Add(buffer);Reads++;}
            byte check=(byte)((offset>>19)%251);
            for(int i=0;i<count;i++)buffer[i]=check;
            return count;
        }
        public void DownloadPin(Entry entry,string local,Action<long,long> cb) { throw new Exception(); }
        public void Download(string path,string local,Action<long,long> cb) { throw new Exception(); }
        public void Upload(string path,string local,Action<long,long> cb,bool overwrite,Func<string> alternate=null) {
            if(!Legacy)throw new Exception("legacy unexpectedly called");
            if(path==FailOnce){FailOnce=null;throw new IOException("try-again");}
            LegacyPaths.Add(path);
            byte[] raw=File.ReadAllBytes(local);
            Server.Write(raw,0,raw.Length); Published++;
        }
        public long BeginStage(string id,string path,bool replace,out bool done,string baseTag,out string conflict,out long deltaBase) {
            deltaBase=Delta ? (BaseBytes==null ? 0 : BaseBytes.Length) : -1;
            conflict=null;
            if(baseTag!=ExpectedTag||replace!=(ExpectedTag!=null))throw new Exception("base lost: "+baseTag);
            lock(Server) {
                Starts++;
                done=Published>0;
                if(Legacy)return -1;
                if(key!=null && id!=key)throw new Exception("wrong session after restart");
                key=id;
                return Server.Length;
            }
        }
        static string Digest(byte[] bytes,int offset,int count) {
            using(var h=System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(h.ComputeHash(bytes,offset,count));
        }
        public long ReuseStage(string id,long offset,int count,long expected,string digest) {
            lock(Server) {
                if(!Delta||key!=id||offset!=Server.Length)throw new Exception("unexpected reuse");
                Probes++;
                if(BaseBytes!=null&&offset+count<=BaseBytes.Length&&Digest(BaseBytes,(int)offset,count)==digest)
                    Server.Write(BaseBytes,(int)offset,count);
                else if(count<=offset&&Digest(Server.GetBuffer(),0,count)==digest)
                    Server.Write(Server.GetBuffer(),0,count);
                else return -1;
                Reused++;
                if(LoseReuseAck){LoseReuseAck=false;throw new IOException("lost reuse ack");}
                return Server.Length;
            }
        }
        public long PushStage(string id,long offset,byte[] bytes,int count,long expected=0,string digest=null) {
            if(digest!=null&&Digest(bytes,0,count)!=digest)throw new Exception("delta fallback hash");
            ChunkStarted.Set();
            ChunkContinue.WaitOne(9000);
            lock(Server) {
                if(key!=id||offset!=Server.Length)throw new Exception("offset mismatch");
                if(FirstOffset<0)FirstOffset=offset;
                Server.Position=offset; Server.Write(bytes,0,count);
                Chunks++;
                if(LoseAck){LoseAck=false;throw new IOException("lost-ack");}
                return Server.Length;
            }
        }
        public bool FinishStage(string id,long size,string path,out string conflict) {
            conflict=Alternate;
            lock(Server) {
                if(key!=id||size!=Server.Length)throw new Exception("finish mismatch");
                if(++Finishes==1)return false;
                Published++;return true;
            }
        }
        public void ReadStage(string id,string path,long offset,byte[] bytes,int count) {
            lock(Server) {
                Reads++;
                if(FailRead)throw new IOException("read disabled");
                if(key!=id||offset+count>Server.Length)throw new Exception("read mismatch");
                Server.Position=offset;
                if(Server.Read(bytes,0,count)!=count)throw new Exception("short remote read");
            }
        }
        public void CancelStage(string id) {lock(Server){if(key!=id)throw new Exception("bad cancel");Server.SetLength(0);key=null;Cancels++;}}
    }

    class UploadTests {
        const string PathName="/Test/file";
        const int M=1024*1024;
        static readonly byte[] data = new byte[M];
        static string root;
        static void Check(bool yes,string s) {if(!yes)throw new Exception(s);}
        static void Until(Func<bool> ready,Storage s,string stage) {
            DateTime end=DateTime.UtcNow.AddSeconds(12);
            while(!ready()){
                if(DateTime.UtcNow>end)throw new Exception(stage+" timed out, "+s.Error+" status "+s.Status);
                Thread.Sleep(20);
            }
        }
        static void Start(Storage s,int length) {
            s.Create(PathName);
            s.Truncate(PathName,length*M);
            for(int i=0;i<length;i++)s.Write(PathName,(long)i*M,data,M);
        }
        static void Verify(byte[] result,int length) {
            Check(result.Length==length*M,"length");
            for(int i=0;i<result.Length;i++)if(result[i]!=data[i%M])throw new Exception("bad data "+i);
        }
        static void TestResume() {
            string dir=Path.Combine(root,"resume");
            var d=new Dav();
            using(var s=new Storage(d,dir)) {
                Start(s,28);
                Until(()=>d.Chunks>=14,s,"live streaming");
                Check(d.Published==0&&d.Finishes==0,"published while writing");
                byte[] sample=new byte[512];
                Check(s.Read(PathName,12345,sample,sample.Length)==sample.Length,"read");
                Check(sample.SequenceEqual(data.Skip(12345).Take(512)),"released bytes became zero");
                Check(d.Reads>0,"not using sparse file");
                d.FailRead=true;
                try{s.Read(PathName,12345,sample,sample.Length);throw new Exception("silent zero return");}
                catch(IOException){}
                d.FailRead=false;
                s.Paused=true;
                s.Write(PathName,28L*M,data,M);
                s.Commit(PathName);
                Check(s.UploadQueue().SequenceEqual(new[]{PathName}),"missing queue");
            }
            d.FirstOffset=-1;
            using(var s=new Storage(d,dir)){
                Check(s.Paused&&s.Busy,"pause persisted");
                s.Paused=false;
                Until(()=>!s.Busy,s,"resume");
                Check(d.FirstOffset==28L*M,"replayed prefix");
                Check(d.Published==1,"finish receipt");
                Verify(d.Server.ToArray(),29);
            }
            Console.WriteLine("OK early upload, sparse read, missing remote, pause, restart, resume, finish 202");
        }
        static void TestCancel(){
            string dir=Path.Combine(root,"cancel");
            var d=new Dav();
            using(var s=new Storage(d,dir)) {
                Start(s,24);
                Until(()=>d.Chunks>=12,s,"cancel upload");
                s.Paused=true;
                s.Commit(PathName);
                s.CancelUpload(PathName);
                Until(()=>!s.Busy,s,"cancel");
                string saved=Directory.GetFiles(Path.Combine(dir,"Cancelled"),"file",SearchOption.AllDirectories).Single();
                Verify(File.ReadAllBytes(saved),24);
                Check(d.Published==0&&d.Cancels==1,"cancel published");
            }
            Console.WriteLine("OK cancel restores all sparse bytes to a local copy");
        }
        static void TestGuardedQueue(bool temp,bool preview=false){
            string dir=Path.Combine(root,preview?"preview-save":temp?"temp-save":"conflict");
            var d=new Dav{OldTag="\"initial\"",ExpectedTag="\"initial\"",Alternate="/Test/file (конфликт abc)"};
            using(var s=new Storage(d,dir)){
                s.Paused=true;
                var src=temp?"/Test/save.tmp":PathName;
                if(temp){
                    var b=new byte[3];
                    Check(s.Read(PathName,0,b,3)==3,"read original before temp");
                    d.OldTag="\"changed\"";
                    s.Refresh();
                    s.Create(src);
                }else{
                    d.OldTag="\"changed\"";
                    var opened=d.ExpectedTag;
                    if(preview){
                        Check(s.Read(PathName,0,new byte[3],3)==3,"newer preview");
                        d.ExpectedTag="";
                    }
                    s.Truncate(src,0,opened);
                }
                s.Write(src,0,new byte[]{4,5,6},3);
                s.Commit(src);
                if(temp)s.Move(src,PathName,true);
                Check(s.UploadQueue().SequenceEqual(new[]{PathName}),"wrong destination");
            }
            using(var s=new Storage(d,dir)){
                string result=null;
                s.OnConflict=path=>result=path;
                s.Paused=false;
                Until(()=>!s.Busy&&result!=null,s,"guarded queue");
                Check(result==d.Alternate&&d.Server.ToArray().SequenceEqual(new byte[]{4,5,6}),"lost guarded bytes");
            }
            Console.WriteLine("OK conflict queue persists original ETag and reports sibling, temporary file="+temp);
        }
        static void TestEdit(){
            string dir=Path.Combine(root,"edit");
            var d=new Dav();
            using(var s=new Storage(d,dir)) {
                Start(s,24);
                Until(()=>d.Chunks>=12,s,"edit live");
                s.Write(PathName,0,new byte[]{242,17},2);
                s.Commit(PathName);
                Until(()=>!s.Busy,s,"edit");
                var a=d.Server.ToArray();
                Check(d.Cancels==1&&a[0]==242&&a[1]==17,"edit lost");
                a[0]=data[0];a[1]=data[1];Verify(a,24);
            }
            Console.WriteLine("OK random edit invalidates remote prefix before reupload");
        }
        static void TestDiscard(){
            string dir=Path.Combine(root,"open");
            var d=new Dav();
            using(var s=new Storage(d,dir)) {
                Start(s,18);
                Until(()=>d.Chunks>=9,s,"live prefix");
            }
            using(var s=new Storage(d,dir)){
                Thread.Sleep(200);
                Check(s.Busy&&s.Error.Length>0&&d.Finishes==0,"partial published");
                byte[] sample=new byte[512];
                s.Read(PathName,0,sample,512);
                Check(sample.SequenceEqual(data.Take(512)),"recovered prefix");
                s.CancelUpload(PathName);
                Until(()=>!s.Busy,s,"cancel open");
            }
            Console.WriteLine("OK killed writer retained, not published");
        }
        static void TestLostAck(){
            string dir=Path.Combine(root,"network");
            var d=new Dav{LoseAck=true};
            using(var s=new Storage(d,dir)) {
                Start(s,10);
                Until(()=>d.Chunks>=1,s,"ack loss");
                s.Commit(PathName);
                s.Refresh();
                Until(()=>!s.Busy,s,"retry");
                Check(d.Starts>=2&&d.Chunks==5,"lost ACK resent");
                Verify(d.Server.ToArray(),10);
            }
            Console.WriteLine("OK lost ACK retried via server offset");
        }
        static void TestDelta() {
            var d=new Dav{Delta=true,BaseBytes=new byte[10*M],OldTag="\"v1\"",ExpectedTag="\"v1\""};
            new Random(139).NextBytes(d.BaseBytes);
            byte[] updated=(byte[])d.BaseBytes.Clone();
            updated[5*M]^=1;
            using(var s=new Storage(d,Path.Combine(root,"delta-change"))){
                s.Truncate(PathName,0,d.ExpectedTag);
                s.Write(PathName,0,updated,updated.Length);
                s.Commit(PathName);
                Until(()=>!s.Busy,s,"delta changed block");
                Check(d.Chunks==1&&d.Reused==4&&s.DeltaSavedBytes==8L*M,"delta savings");
                Check(d.Server.ToArray().SequenceEqual(updated),"delta bytes");
            }
            d=new Dav{Delta=true};
            using(var s=new Storage(d,Path.Combine(root,"delta-new"))){
                s.Create(PathName);
                s.Write(PathName,0,updated,updated.Length);
                s.Commit(PathName);
                Until(()=>!s.Busy,s,"delta unique blocks");
                Check(d.Chunks==5&&d.Probes==0&&s.DeltaSavedBytes==0,"extra round trips for unique blocks");
            }
            d=new Dav{Delta=true,LoseReuseAck=true};
            using(var s=new Storage(d,Path.Combine(root,"delta-repeat"))){
                Start(s,10);
                s.Commit(PathName);
                Until(()=>!s.Busy,s,"delta resume");
                Check(d.Starts>=2&&d.Chunks==1&&d.Reused==4,"recovered prefix replayed");
                Check(s.DeltaSavedBytes==6L*M,"only directly acknowledged reuse counts");
                Verify(d.Server.ToArray(),10);
            }
            Console.WriteLine("OK Delta 10 MiB edit sends 2 MiB, new unique blocks skip probes, repeated blocks resume after lost ACK");
        }
        static void TestLegacy(){
            string dir=Path.Combine(root,"legacy");
            var d=new Dav{Legacy=true};
            using(var s=new Storage(d,dir)) {
                Start(s,10);
                Until(()=>d.Starts>=1,s,"legacy init");
                Check(d.Published==0,"legacy partial");
                s.Commit(PathName);
                Until(()=>!s.Busy,s,"legacy");
                Verify(d.Server.ToArray(),10);
            }
            Console.WriteLine("OK legacy upload waits for local commit");
        }
        static void TestPlan(){
            string dir=Path.Combine(root,"plan");
            var d=new Dav{Legacy=true};
            const string first="/Test/first",second="/Test/second",last="/Test/last";
            using(var s=new Storage(d,dir)){
                s.Paused=true;
                foreach(string file in new[]{last,second,first}){
                    s.Create(file);s.Write(file,0,data,1024);s.Commit(file);
                }
                s.PlanUpload(last,true,-1,false);
                s.PlanUpload(first,null,1,false);
            }
            using(var s=new Storage(d,dir)){
                var before=s.TransfersNow();
                Check(before.Length==3&&before.Single(t=>t.Path==last).Held&&before.Single(t=>t.Path==first).Priority==1,"lost plan");
                s.Paused=false;
                Until(()=>s.Completions==2,s,"queued priority");
                Check(s.TransferState(last)=="paused"&&d.LegacyPaths.SequenceEqual(new[]{first,second}),"priority or individual pause");
                d.FailOnce=last;
                s.PlanUpload(last,false,null,false);
                Until(()=>s.TransferState(last)=="error",s,"retry error");
                Check(s.TransferFaults==1,"missing failure");
                s.PlanUpload(last,null,null,true);
                Until(()=>!s.Busy,s,"manual retry");
                Check(s.Read("/Test/large",0,data,512)==512,"read log");
                long sent,read;
                var rows=s.History(out sent,out read);
                Check(rows.Length==4&&rows[0].Incoming&&read>=512&&sent==3072,"traffic log");
            }
            using(var s=new Storage(d,dir)){
                long sent,read;
                Check(s.History(out sent,out read).Length==4&&read>=512&&sent==3072,"persistent history");
                Check(!File.ReadAllText(dir+".traffic").Contains("/Test"),"plaintext history");
                s.ClearRecords();
            }
            using(var s=new Storage(d,dir)){
                long sent,read;
                Check(s.History(out sent,out read).Length==0&&read==0&&sent==0,"clear history");
            }
            Console.WriteLine("OK queue persistence, priorities, individual pause/retry, encrypted history and counters");
        }
        static void TestPauseInFlight(bool single=false){
            string dir=Path.Combine(root,single?"inflight-single":"inflight");
            var d=new Dav();d.ChunkContinue.Reset();
            using(var s=new Storage(d,dir)){
                Start(s,10);
                Check(d.ChunkStarted.WaitOne(3000),"no active chunk");
                if(single)s.PlanUpload(PathName,true,null,false);else s.Paused=true;
                s.Commit(PathName);
                d.ChunkContinue.Set();
                Until(()=>d.Chunks>0,s,"in-flight ACK");
                Thread.Sleep(150);
                Check(d.Chunks==1&&d.Published==0,"continued through pause");
                if(single)s.PlanUpload(PathName,false,null,false);else s.Paused=false;
                Until(()=>!s.Busy,s,"resume from ACK");
                Verify(d.Server.ToArray(),10);
            }
            Console.WriteLine("OK pause while writing and resume at chunk boundary");
        }
        static void TestRevokedQueue(){
            string dir=Directory.CreateDirectory(Path.Combine(root,"revoked")).FullName;
            string id=Path.Combine(dir,"original");
            File.WriteAllText(id+".queue","+"+PathName);
            File.WriteAllText(id+".data","local edits");
            var d=new Dav{Legacy=true};
            var writable=new FolderQuota{id="first",name="Test",role="write"};
            using(var s=new Storage(d,dir,roots:new FolderQuota[0])){
                Check(s.TransferState(PathName)=="error"&&d.Published==0,"restored upload ignored missing root");
                s.ChangedFolders(new[]{new FolderQuota{name="Test",role="read"}});
                Check(s.TransfersNow().Single().Failed&&File.Exists(id+".queue"),"read-only job not preserved");
                s.CancelUpload(PathName);
                Until(()=>!s.Busy,s,"recover locally");
                Check(File.ReadAllText(Directory.GetFiles(Path.Combine(dir,"Cancelled"),"file",SearchOption.AllDirectories).Single())=="local edits" &&
                    d.Published==0,"cannot recover revoked upload");
            }
            File.WriteAllText(id+".queue","@plan,1,1\n+"+PathName);
            File.WriteAllText(id+".data","migration");
            using(var s=new Storage(d,dir,roots:new[]{writable})){
                Check(s.TransferState(PathName)=="paused","old queue lost its plan");
                s.PlanUpload(PathName,null,1,false);
                Check(File.ReadAllText(id+".queue").StartsWith("@root,first\n"),"old queue not bound to current grant");
            }
            var replacement=new FolderQuota{id="second",name="Test",role="write"};
            using(var s=new Storage(d,dir,roots:new[]{replacement})){
                Check(s.TransferState(PathName)=="error"&&d.Published==0,"queued data crossed roots");
                s.ChangedFolders(new[]{writable});
                s.PlanUpload(PathName,false,null,false);
                Until(()=>!s.Busy,s,"resume migrated job");
                Check(System.Text.Encoding.UTF8.GetString(d.Server.ToArray())=="migration","migration changed data");
            }
            d=new Dav();
            d.ChunkContinue.Reset();
            using(var s=new Storage(d,Path.Combine(root,"revoked-active"),roots:new[]{writable})){
                Start(s,10);
                Check(d.ChunkStarted.WaitOne(3000),"missing active job");
                s.Commit(PathName);
                s.ChangedFolders(new FolderQuota[0]);
                d.ChunkContinue.Set();
                Until(()=>{var jobs=s.TransfersNow();return jobs!=null&&jobs.Length==1&&!jobs[0].Active;},s,"policy refresh");
                Check(d.Chunks==1&&d.Published==0&&s.TransferState(PathName)=="error","continued past revocation");
                s.ChangedFolders(new[]{writable});
                Until(()=>!s.Busy,s,"permission restored");
                Verify(d.Server.ToArray(),10);
            }
            Console.WriteLine("OK restored queue waits for grants, local recovery and in-flight write revocation");
        }
        static void TestPartial(){
            string dir=Path.Combine(root,"preallocated");
            var d=new Dav();
            using(var s=new Storage(d,dir)){
                Start(s,10);
                s.Truncate(PathName,20L*M);
                try{s.Commit(PathName);throw new Exception("incomplete committed");}catch(IOException){}
                Thread.Sleep(200);
                Check(d.Finishes==0&&s.Error.Length>0,"published unfinished preallocation");
            }
            Console.WriteLine("OK incomplete preallocation not published");
        }
        static void TestBuffers(){
            var d=new Dav();
            using(var s=new Storage(d,Path.Combine(root,"buffers"))){
                string path="/Test/large";
                var dst=new byte[512*1024];
                for(int i=0;i<256;i++){
                    int got=s.Read(path,(long)i*dst.Length,dst,dst.Length);
                    Check(got==dst.Length && dst[0]==i%251 && dst[got-1]==i%251,"sequential corruption");
                }
                Check(d.Buffers.Count==4,"sequential allocations "+d.Buffers.Count);
                Console.WriteLine("OK 128 MiB sequential, "+d.Reads+" GET, "+d.Buffers.Count+" read buffers");
                System.Threading.Tasks.Parallel.For(0,8,delegate(int id){
                    byte[] copy=new byte[128*1024];
                    for(int i=0;i<64;i++){
                        long offset=(8192L+((i*5+id*13)%109))*524288-555;
                        int n=s.Read(path,offset,copy,copy.Length);
                        Check(n==copy.Length,"short concurrent");
                        for(int j=0;j<n;j+=17)Check(copy[j]==(byte)(((offset+j)>>19)%251),"concurrent corruption");
                    }
                });
                Check(s.Read(path,5L*1024*1024*1024,dst,dst.Length)==777,"tail");
                Console.WriteLine("OK 8 concurrent readers above 4 GiB, "+d.Reads+" GET, "+d.Buffers.Count+" buffers");
            }
        }
        static int Main() {
            try {
                root=System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"fixture-"+Guid.NewGuid().ToString("N"));
                new Random(421).NextBytes(data);
                LimitsTests.Run(root);
                TestGuardedQueue(false);TestGuardedQueue(true);TestGuardedQueue(false,true);
                WorkspaceTests.Run(root);TestBuffers();TestResume();TestCancel();TestEdit();TestDiscard();TestLostAck();TestLegacy();TestPauseInFlight();TestPartial();TestRevokedQueue();
                TestPauseInFlight(true);TestPlan();TestDelta();
                return 0;
            }catch(Exception ex){Console.WriteLine(ex.ToString());return 1;}
        }
    }
}
