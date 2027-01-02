using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Net;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
namespace SpaceDrive {
    // Snapshot deltas invalidate only relevant paths. Re-fetch the profile after a policy change.
    internal sealed class ChangeFeed:IDisposable {
        [DllImport("shell32.dll",CharSet=CharSet.Unicode)]
        static extern void SHChangeNotify(uint ev,uint flags,string path,IntPtr other);
        public volatile string Error="";
        readonly Profile p;
        readonly Storage storage;
        readonly SpaceFs fs;
        readonly ManualResetEvent closed=new ManualResetEvent(false);
        volatile HttpWebRequest active,ecoPoll;
        volatile bool stopping,forced,eco;
        internal volatile ActivitySnapshot Latest;
        internal void SetEco(bool enabled){
            eco=enabled;
            // Resume live progress immediately, without forcing a profile refresh.
            if(!enabled){
                var poll=ecoPoll;
                if(poll!=null)try{poll.Abort();}catch(ObjectDisposedException){}
            }
        }
        public void RefreshNow(){forced=true;try{var req=active;if(req!=null)req.Abort();}catch(ObjectDisposedException){}}
        static string Parent(string path){int slash=path.LastIndexOf('/');return slash<1?"/":path.Substring(0,slash);}
        void FilesChanged(ActivitySnapshot before,ActivitySnapshot next){
            if(before==null||before==next||next.Items.Length==0)return;
            long previous=before.Items.Length==0?0:before.Items[0].Seq;
            if(previous==next.Items[0].Seq)return;
            var updates=next.Items.Where(x=>x.Seq>previous).ToArray();
            if(updates.Length==0)return;
            bool lost=updates.Length>=40 || (previous>0 && !next.Items.Any(x=>x.Seq==previous));
            var paths=updates.SelectMany(a=>String.IsNullOrEmpty(a.To)?new[]{a.Path}:new[]{a.Path,a.To}).Distinct().ToArray();
            string[] dirs;
            if(lost){dirs=storage.ChangedFolders(p.folders);storage.Local.RequestSync();}
            else{storage.RefreshPaths(paths);dirs=paths.Select(Parent).Distinct().ToArray();storage.Local.RequestSyncIfPinned(paths);}
            foreach(var dir in dirs)if(!stopping)SHChangeNotify(0x1000,0x0005,p.drive+":"+fs.View.Show(dir).Replace('/','\\'),IntPtr.Zero);
        }
        public ChangeFeed(Profile profile,Storage files,SpaceFs volume){
            p=profile;storage=files;fs=volume;
            new Thread(Run){Name="Space changes",IsBackground=true}.Start();
        }
        internal static ActivitySnapshot ReadSnapshot(HttpStatusCode status,Stream body,string revision,ActivitySnapshot latest,
            out string next,ref bool refresh,long length=-1){
            // A 204 acknowledges our current cursor. Never accept it as an
            // initial snapshot or after invalidation. Old servers still send 200.
            if(status==HttpStatusCode.NoContent&&!refresh&&latest!=null&&revision.Length==64&&revision==latest.Cursor){
                next=revision;return latest;
            }
            if(status!=HttpStatusCode.OK)throw new InvalidDataException();
            const int max=2<<20;
            string raw;
            if(length>0 && length<=65536){
                // Small events already have a byte count. Avoid a second UTF-16 copy.
                raw=AccountApi.ReadUtf8(body,length,65536,"Invalid event length");
                if(raw.Length>0 && raw[0]=='\uFEFF')raw=raw.Substring(1);
            }else using(var reader=new StreamReader(body,Encoding.UTF8)){
                var text=new StringBuilder();var chunk=new char[2048];int n;
                while((n=reader.Read(chunk,0,chunk.Length))>0){
                    if(text.Length+n>max)throw new InvalidDataException();
                    text.Append(chunk,0,n);
                }
                raw=text.ToString();
            }
            var j=new JavaScriptSerializer{MaxJsonLength=max,RecursionLimit=10};
            if(raw.StartsWith("{\"revision\":\"",StringComparison.Ordinal)){
                next=j.Deserialize<System.Collections.Generic.Dictionary<string,string>>(raw)["revision"];
                if(next.Length!=64||next.Any(ch=>!Uri.IsHexDigit(ch)))throw new InvalidDataException();
                if(revision!=""&&revision!=next)refresh=true;
                return null;
            }
            var snap=j.Deserialize<ActivitySnapshot>(raw);
            snap.Prepare();next=snap.Cursor;
            if(next.Any(ch=>!Uri.IsHexDigit(ch)))throw new InvalidDataException();
            if(latest!=null&&latest.Policy!=snap.Policy)refresh=true;
            return snap;
        }
        void Run(){
            string revision="";
            string password=Program.Reveal(p.secret);
            string auth="Basic "+Convert.ToBase64String(Encoding.UTF8.GetBytes(p.username+":"+password));
            bool refresh=storage.Offline;
            DateTime last=DateTime.UtcNow;
            try{
                while(!stopping){
                    try{
                        if(forced){forced=false;refresh=true;revision="";}
                        var req=(HttpWebRequest)WebRequest.Create("https://"+p.server+"/_space/api/events?live=1&since="+revision);
                        req.Proxy=null;req.AllowAutoRedirect=false;req.Timeout=req.ReadWriteTimeout=48000;
                        Installation.Identify(req,p.username);
                        req.Headers["X-Space-Mounted"]="1";
                        if(!refresh&&Latest!=null&&Latest.Cursor==revision)req.Headers["X-Space-Compact"]="1";
                        req.Headers[HttpRequestHeader.Authorization]=auth;active=req;
                        if(eco){
                            req.Headers["X-Space-Eco"]="1";
                            ecoPoll=req;
                            if(!eco)continue;
                        }
                        if(stopping)break;
                        ActivitySnapshot snap=null;
                        string next;
                        using(var response=(HttpWebResponse)req.GetResponse()){
                            ecoPoll=null;
                            var body=response.StatusCode==HttpStatusCode.NoContent?null:response.GetResponseStream();
                            snap=ReadSnapshot(response.StatusCode,body,revision,Latest,out next,ref refresh,response.ContentLength);
                        }
                        if(stopping)break;
                        if(storage.Offline)refresh=true;
                        if(!refresh&&(DateTime.UtcNow-last).TotalMinutes<3){
                            if(snap!=null)FilesChanged(Latest,snap);
                            Latest=snap;revision=next;
                            continue;
                        }
                        if(closed.WaitOne(650))break;
                        var info=AccountApi.Fetch(p.server,p.username,password,false);
                        if(stopping)break;
                        var view=new WorkspaceView(info.folders,info.owner);
                        // A file event may coincide with the regular profile heartbeat.
                        // Notify the shell even when it did not cause the profile fetch.
                        if(!refresh&&snap!=null)FilesChanged(Latest,snap);
                        storage.Local.Authorize(info.folders,info.owner);
                        if(stopping)break;
                        p.Apply(info);fs.Capacity=info.capacityBytes;
                        var folders=storage.ChangedFolders(info.folders);
                        fs.View=view;
                        if(refresh)foreach(var folder in view.Changed(folders)){
                            if(stopping)break;
                            SHChangeNotify(0x1000,0x0005,p.drive+":"+folder.Replace('/','\x5c'),IntPtr.Zero);
                        }
                        Latest=snap;revision=next;
                        last=DateTime.UtcNow;refresh=false;Error="";
                    }catch(Exception e){
                        if(stopping)break;
                        var ex=e as WebException;var resp=ex==null?null:ex.Response as HttpWebResponse;
                        int status=resp==null?0:(int)resp.StatusCode;
                        bool mfa=(status==403&&resp.Headers["X-Space-MFA"]=="required")||e.Message==AccountApi.BrowserRequired;
                        if(resp!=null)resp.Close();
                        if(forced||ecoPoll!=null&&status==0&&ex!=null&&ex.Status==WebExceptionStatus.RequestCanceled)continue;
                        if(status==401||status==403||e is UnauthorizedAccessException){
                            Latest=null;
                            fs.View=new WorkspaceView(new FolderQuota[0],false);
                            storage.ChangedFolders(new FolderQuota[0]);
                            storage.Local.RevokeAll();
                            Error=mfa?AccountApi.BrowserRequired:Lang.T("Проверьте доступ к диску и пароль.", "Check drive access and your password.");
                        }else if(ex!=null && (status==0||status==502||status==503||status==504)
                            && ex.Status!=WebExceptionStatus.TrustFailure && ex.Status!=WebExceptionStatus.SecureChannelFailure
                            && storage.LoseConnection()){
                            fs.View=new WorkspaceView(storage.Local.Folders,storage.Local.Owner);
                            if(!refresh)SHChangeNotify(0x1000,0x0005,p.drive+@":\",IntPtr.Zero);
                        }
                        refresh=true;
                        if(closed.WaitOne(status==404?120000:12000))break;
                    }finally{active=null;ecoPoll=null;}
                }
            }finally{closed.Dispose();}
        }
        public void Dispose(){
            stopping=true;
            try{closed.Set();}catch(ObjectDisposedException){}
            var x=active;if(x!=null)x.Abort();
        }
    }
}
