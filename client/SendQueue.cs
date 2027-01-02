using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace SpaceDrive {
    internal sealed class SendGoneException : IOException {
        internal SendGoneException() : base(Lang.T("Ссылка закрыта или срок её действия истёк.", "Link revoked or expired.")) { }
    }
    internal sealed class SendItem {
        public string id {get;set;}
        public string name {get;set;}
        public long size {get;set;}
        public long offset {get;set;}
        public long expires {get;set;}
        public int limit {get;set;}
        public int downloads {get;set;}
        public bool ready {get;set;}
        public bool @protected {get;set;}
        internal static bool ValidId(string id){
            return id!=null&&id.Length==64&&id.All(c=>c>='a'&&c<='f'||c>='0'&&c<='9');
        }
        internal bool Valid(){
            return ValidId(id)&&!String.IsNullOrEmpty(name)&&name.Length<=255&&name.IndexOfAny(Path.GetInvalidFileNameChars())<0&&
                size>=0&&offset>=0&&offset<=size&&(!ready||offset==size)&&expires>=0&&expires<=253402300799999L&&limit>=0&&downloads>=0;
        }
        internal string Link(Profile p){return "https://"+p.server+"/space/send.html#"+id;}
        internal string Description(){
            string stage=ready?Lang.T("Скачиваний ", "Downloads ")+downloads+(limit>0?Lang.T(" из ", " of ")+limit:""):Lang.T("Загрузка ", "Uploading ")+(size>0?(offset*100d/size).ToString("0.#"):"0")+"%";
            return stage+"   ·   "+(expires==0?Lang.T("Без срока", "Never"):Lang.T("До ", "Until ")+DateTimeOffset.FromUnixTimeMilliseconds(expires).LocalDateTime.ToString("dd.MM HH:mm"))+(@protected?Lang.T("   ·   Пароль", "   ·   Password"):"");
        }
    }

    internal sealed class SendQueue {
        internal sealed class Job {
            public string Id {get;set;}
            public string Path {get;set;}
            public long Size {get;set;}
            public long Stamp {get;set;}
            public string Scope {get;set;}
            internal DateTime Attempt;
            internal bool Blocked;
            internal volatile bool Revoked;
            internal volatile string State;
        }
        sealed class Page{public SendItem[] items{get;set;}}
        const int Chunk=8<<20;
        internal readonly Profile Owner;
        readonly string dir;
        readonly List<Job> jobs=new List<Job>();
        readonly object gate=new object();
        bool running;
        volatile bool stopped;
        volatile HttpWebRequest request;
        static volatile string progress="";
        internal static string Display{get{return progress;}}
        internal bool Busy{get{lock(gate)return jobs.Any(j=>!j.Blocked);}}
        internal string Status(string id){
            lock(gate){var j=jobs.FirstOrDefault(x=>x.Id==id);return j==null?"":j.State??Lang.T("В очереди", "Queued");}
        }
        internal string PathFor(string id){return Path.Combine(dir,id+".job");}
        internal SendQueue(Profile p){
            Owner=p;dir=p.Cache()+".send";
            if(!Directory.Exists(dir))return;
            foreach(string path in Directory.EnumerateFiles(dir,"*.job").Take(128)){
                if(!SendItem.ValidId(Path.GetFileNameWithoutExtension(path)))continue;
                try{
                    var j=new JavaScriptSerializer().Deserialize<Job>(Program.Reveal(File.ReadAllText(path)));
                    if(j.Scope==dir&&SendItem.ValidId(j.Id)&&path==PathFor(j.Id)&&Local(p,j.Path)){
                        j.State=Lang.T("Ожидание сети", "Waiting for network");jobs.Add(j);
                    }
                }catch(Exception){}
            }
            Start();
        }
        internal static bool Local(Profile p,string file){
            try{
                if(String.IsNullOrEmpty(file)||file.Length<4||file[1]!=':'||file[2]!='\\'||file.IndexOf(':',2)>=0||
                    file.Contains("/")||!String.Equals(file,Path.GetFullPath(file),StringComparison.Ordinal)||
                    String.Equals(file.Substring(0,1),p.drive,StringComparison.OrdinalIgnoreCase))return false;
                var type=new DriveInfo(file.Substring(0,3)).DriveType;
                return type==DriveType.Fixed||type==DriveType.Removable;
            }catch(Exception){return false;}
        }
        internal static FileInfo Inspect(Profile p,string file){
            if(!Local(p,file))throw new IOException(Lang.T("Выберите файл на локальном диске вне Veldisk.", "Choose a local file outside Veldisk."));
            var info=new FileInfo(file);
            if(!info.Exists||(info.Attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                throw new IOException(Lang.T("Нужен обычный локальный файл, доступный для чтения.", "Choose a regular local file with read access."));
            return info;
        }
        internal SendItem Create(FileInfo original,int hours,int limit,bool once,string password){
            lock(gate){if(stopped||jobs.Count>=128)throw new IOException(Lang.T("Очередь недоступна или заполнена.", "Queue unavailable or full."));}
            var f=Inspect(Owner,original.FullName);
            if(original.Length!=f.Length||original.LastWriteTimeUtc!=f.LastWriteTimeUtc)throw new IOException(Lang.T("Файл изменился. Откройте его заново.", "File changed. Reopen it."));
            using(File.OpenRead(f.FullName)){}
            var item=CollabApi.Call<SendItem>(Owner,"send/create",new{name=f.Name,size=f.Length,hours=hours,limit=limit,deleteFirst=once,password=password});
            if(item==null||!item.Valid()||item.size!=f.Length||item.name!=f.Name)throw new IOException(Lang.T("Сервер не подтвердил ссылку.", "The server did not confirm the link."));
            var job=new Job{Id=item.id,Path=f.FullName,Size=f.Length,Stamp=f.LastWriteTimeUtc.Ticks,Scope=dir};
            try{
                lock(gate){
                    if(stopped)throw new IOException(Lang.T("Диск отключён.", "Drive disconnected."));
                    Directory.CreateDirectory(dir);
                    string temp=PathFor(job.Id)+".new";
                    try{
                        File.WriteAllText(temp,Program.Protect(new JavaScriptSerializer().Serialize(job)));
                        File.Move(temp,PathFor(job.Id));
                    }finally{if(File.Exists(temp))File.Delete(temp);}
                    jobs.Add(job);Start();
                }
            }catch(Exception){
                try{CollabApi.Call<SendItem>(Owner,"send/revoke",new{id=item.id});}catch(Exception){}
                throw;
            }
            return item;
        }
        internal SendItem[] List(){
            var result=CollabApi.Call<Page>(Owner,"send/list",new{});
            if(result==null||result.items==null||result.items.Length>128||result.items.Any(x=>x==null||!x.Valid()))
                throw new IOException(Lang.T("Не удалось прочитать список ссылок.", "Could not load links."));
            lock(gate){
                foreach(var j in jobs.ToArray()){
                    if(j.Attempt!=DateTime.MinValue&&!result.items.Any(x=>x.id==j.Id)){
                        // Only a per-link resume check may retire a local job. A list can predate creation.
                        j.Attempt=DateTime.MinValue;
                    }
                }
            }
            return result.items;
        }
        void Forget(Job job){
            lock(gate){
                job.Revoked=true;
                jobs.Remove(job);
                try{File.Delete(PathFor(job.Id));}catch(IOException){}catch(UnauthorizedAccessException){}
            }
        }
        internal void Revoke(string id){
            try{CollabApi.Call<SendItem>(Owner,"send/revoke",new{id=id});}
            catch(SendGoneException){}
            lock(gate){
                var j=jobs.FirstOrDefault(x=>x.Id==id);
                if(j!=null)Forget(j);
            }
        }
        internal void Retry(string id){
            lock(gate){
                var j=jobs.FirstOrDefault(x=>x.Id==id);
                if(j==null)return;
                j.Attempt=DateTime.MinValue;j.Blocked=false;Start();
            }
        }
        internal void Stop(){
            stopped=true;
            var req=request;if(req!=null)try{req.Abort();}catch(Exception){}
            progress="";
        }
        void Start(){
            lock(gate){
                if(stopped||running||jobs.Count==0)return;
                running=true;Task.Run((Func<Task>)Run);
            }
        }
        async Task Run(){
            while(true){
                Job job;
                lock(gate){
                    if(stopped||jobs.Count==0||jobs.All(x=>x.Blocked)){
                        running=false;if(!stopped)progress="";return;
                    }
                    job=jobs.FirstOrDefault(x=>!x.Blocked&&x.Attempt<=DateTime.UtcNow);
                }
                if(job==null){await Task.Delay(1500).ConfigureAwait(false);continue;}
                try{Upload(job);if(!stopped)Forget(job);}
                catch(Exception e){
                    if(stopped||job.Revoked)continue;
                    if(e is SendGoneException){Forget(job);continue;}
                    bool local=e is FileNotFoundException||e is DirectoryNotFoundException||e is InvalidDataException||e is UnauthorizedAccessException;
                    lock(gate){
                        job.Blocked=local;
                        job.Attempt=DateTime.UtcNow.AddSeconds(25);
                        job.State=local?Lang.T("Исходник изменился или недоступен", "Original changed or unavailable"): Lang.T("Повтор через 25 с", "Retry in 25 s");
                        progress=job.State+" · "+Path.GetFileName(job.Path);
                    }
                }
            }
        }
        void Upload(Job job){
            var item=CollabApi.Call<SendItem>(Owner,"send/resume",new{id=job.Id});
            if(item==null||!item.Valid()||item.id!=job.Id||item.size!=job.Size)throw new IOException();
            if(item.ready||stopped||job.Revoked)return;
            using(var src=new FileStream(job.Path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan)){
                var f=Inspect(Owner,job.Path);
                if(src.Length!=job.Size||f.LastWriteTimeUtc.Ticks!=job.Stamp||item.name!=f.Name)
                    throw new InvalidDataException();
                var scratch=new byte[64*1024];
                var bytes=new byte[4097];
                var json=new JavaScriptSerializer();
                src.Position=item.offset;
                while(item.offset<item.size){
                    if(stopped||job.Revoked)return;
                    job.State=Lang.T("Загрузка ", "Uploading ")+(item.offset*100.0/job.Size).ToString("0.#")+"%";
                    progress=job.State+" · "+f.Name;
                    long take=Math.Min(Chunk,item.size-item.offset);
                    var req=(HttpWebRequest)WebRequest.Create("https://"+Owner.server+"/_space/api/send/part");
                    req.Method="POST";req.Proxy=null;req.AllowAutoRedirect=false;req.AllowWriteStreamBuffering=false;
                    req.Timeout=req.ReadWriteTimeout=180000;req.ContentLength=take;req.ContentType="application/octet-stream";
                    req.Headers["X-Space"]="1";req.Headers["X-Space-Send"]=job.Id;
                    req.Headers["X-Space-Offset"]=item.offset.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    req.Headers[HttpRequestHeader.Authorization]="Basic "+Convert.ToBase64String(Encoding.UTF8.GetBytes(Owner.username+":"+Program.Reveal(Owner.secret)));
                    request=req;
                    try{
                        if(stopped||job.Revoked){req.Abort();return;}
                        using(var dst=req.GetRequestStream()){
                            long remaining=take;
                            while(remaining>0){
                                if(stopped||job.Revoked){req.Abort();return;}
                                int n=src.Read(scratch,0,(int)Math.Min(remaining,scratch.Length));
                                if(n==0)throw new EndOfStreamException();
                                TransferLimits.Upload.Write(dst,scratch,n);
                                remaining-=n;
                            }
                        }
                        using(var res=(HttpWebResponse)req.GetResponse()){
                            if(res.StatusCode!=HttpStatusCode.OK||res.ContentLength>4096)throw new IOException();
                            int len=0,n;
                            using(var body=res.GetResponseStream())while(len<bytes.Length&&(n=body.Read(bytes,len,bytes.Length-len))>0)len+=n;
                            if(len>=bytes.Length)throw new IOException();
                            var next=json.Deserialize<SendItem>(Encoding.UTF8.GetString(bytes,0,len));
                            if(next==null||!next.Valid()||next.id!=job.Id||next.offset!=item.offset+take||next.size!=job.Size)throw new IOException();
                            item=next;
                        }
                    }catch(WebException e){
                        using(var response=e.Response as HttpWebResponse)
                            if(response!=null&&response.StatusCode==HttpStatusCode.Gone)throw new SendGoneException();
                        throw;
                    }
                    finally{request=null;}
                }
                if(stopped||job.Revoked)return;
                var done=CollabApi.Call<SendItem>(Owner,"send/finish",new{id=job.Id});
                if(done==null||!done.ready||done.id!=job.Id)throw new IOException();
            }
        }
    }
}
