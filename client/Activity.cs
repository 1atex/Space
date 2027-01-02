using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace SpaceDrive {
    internal sealed class ActivityEntry {
        public string User {get;set;}
        public string Path {get;set;}
        public string To {get;set;}
        public string Action {get;set;}
        public bool Dir {get;set;}
        public long Seq {get;set;}
        public long At {get;set;}
        public long Done {get;set;}
        public long Total {get;set;}
        public bool Sending { get {return Action=="upload";} }
        internal string Destination {get{return String.IsNullOrEmpty(To)?Path:To;}}
        internal string DisplayPath(WorkspaceView view){
            return (view==null?Destination:view.Show(Destination)).Trim('/').Replace('/','\\');
        }
        internal bool Matches(string query,WorkspaceView view){
            return query.Length==0 || User.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 ||
                DisplayPath(view).IndexOf(query.Replace('/','\\'),StringComparison.OrdinalIgnoreCase)>=0;
        }
        internal string LocalTarget(string drive,WorkspaceView view){
            if(view==null||drive==null||drive.Length!=1||drive[0]<'D'||drive[0]>'Z'||!ActivitySnapshot.Valid(Destination))return null;
            string shown=view.Show(Destination);
            try{
                if(!ActivitySnapshot.Valid(shown)||!String.Equals(view.Resolve(shown),Destination,StringComparison.OrdinalIgnoreCase))return null;
            }catch(FileNotFoundException){return null;}
            return drive+":"+shown.Replace('/','\\');
        }
        public DateTime Utc {get {return DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;}}
        public string Text {
            get {
                switch(Action){
                case "upload":return Lang.T("загружает", "is uploading");
                case "edit":return Lang.T("открыл на запись", "opened for editing");
                case "create":return Lang.T("добавил файл", "added a file");
                case "replace":return Lang.T("обновил файл", "updated a file");
                case "delete":return Lang.T("удалил", "deleted");
                case "move":return Lang.T("переместил", "moved");
                case "mkdir":return Lang.T("создал папку", "created a folder");
                case "restore":return Lang.T("восстановил", "restored");
                case "copy":return Lang.T("скопировал", "copied");
                case "online":return Lang.T("в сети", "is online");
                default:return Lang.T("изменил", "changed");
                }
            }
        }
    }

    internal sealed class ActivitySnapshot {
        public string Cursor {get;set;}
        public string Policy {get;set;}
        public ActivityEntry[] Items {get;set;}
        public ActivityEntry[] Active {get;set;}
        public ActivityEntry[] Editing {get;set;}
        public string[] Online {get;set;}
        internal ActivityEntry[] Display;
        static readonly ActivityEntry[] Empty=new ActivityEntry[0];
        internal void Prepare(){
            if(Items==null||Online==null||Active==null||Items.Length>40||Active.Length>24||Online.Length>4096||
                String.IsNullOrEmpty(Cursor)||String.IsNullOrEmpty(Policy)||Cursor.Length!=64||Policy.Length!=64)
                throw new InvalidDataException();
            Items=Filter(Items,40);
            Active=Filter(Active,24);
            Editing=Filter(Editing,32);
            if(Editing.Length+Active.Length==0){Display=Items;return;}
            Display=new ActivityEntry[Editing.Length+Active.Length+Items.Length];
            Editing.CopyTo(Display,0);
            Active.CopyTo(Display,Editing.Length);
            Items.CopyTo(Display,Editing.Length+Active.Length);
        }
        static ActivityEntry[] Filter(ActivityEntry[] entries,int limit){
            if(entries==null||entries.Length==0)return Empty;
            int count=0;
            foreach(var item in entries){
                if(!Supported(item))continue;
                entries[count++]=item;
                if(count==limit)break;
            }
            if(count==0)return Empty;
            if(count!=entries.Length)Array.Resize(ref entries,count);
            return entries;
        }
        static bool Supported(ActivityEntry item){
            return item!=null&&Valid(item.Path)&&(String.IsNullOrEmpty(item.To)||Valid(item.To))&&
                item.At>=0&&item.At<=253402300799999L&&!String.IsNullOrEmpty(item.User);
        }
        static readonly char[] InvalidChars=System.IO.Path.GetInvalidFileNameChars();
        internal static bool Valid(string path){
            if(String.IsNullOrEmpty(path)||path.Length>4096||path[0]!='/')return false;
            // Validate segments in-place. Avoid building a string array and
            // cloning the Windows character table per component for every event.
            int start=1;
            while(start<path.Length){
                int slash=path.IndexOf('/',start);
                int end=slash<0?path.Length:slash;
                if(end==start||path[end-1]==' '||path[end-1]=='.'||path.IndexOfAny(InvalidChars,start,end-start)>=0)return false;
                if(slash<0)return true;
                start=end+1;
            }
            return false;
        }
    }
    internal sealed partial class Dashboard {
        readonly HashSet<string> silenced=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly string[] NoUsers=new string[0];
        static readonly ActivityEntry[] NoEntries=new ActivityEntry[0];
        string muteFile,activityTarget,noticeFile;
        ActivitySnapshot lastSeen;
        long rateStamp,bytesAt;
        string down="";
        DateTime toastAfter;
        void SetFeedEco(bool enabled){if(feed!=null)feed.SetEco(enabled);}
        internal void StartActivity(){
            LoadShortcuts();
            lastSeen=null;activityTarget=noticeFile=null;silenced.Clear();
            rateStamp=Stopwatch.GetTimestamp();bytesAt=TransferLimits.Download.Bytes;
            muteFile=p.Cache()+".muted";
            try{if(File.Exists(muteFile))foreach(string line in File.ReadAllLines(muteFile))silenced.Add(line);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
        internal void StopActivity(){shortcuts=null;lastSeen=null;activityTarget=noticeFile=null;down="";}
        internal ActivityEntry[] Activity(){return lastSeen==null?NoEntries:lastSeen.Display;}
        internal string[] Online(){return lastSeen==null?NoUsers:lastSeen.Online;}
        internal bool Muted(string path){
            string key="/"+path.Trim('/');
            return silenced.Contains(key.Split('/').Length==2?key:"/"+key.Split('/')[1]);
        }
        internal void SetMuted(string path,bool mute){
            string key="/"+path.Trim('/');
            if(mute)silenced.Add(key);else silenced.Remove(key);
            try{File.WriteAllLines(muteFile,silenced.ToArray());}
            catch(Exception){Note("Veldisk",Lang.T("Не удалось сохранить уведомления на этом ПК.", "Could not save alerts on this PC."));}
        }
        internal string DownloadRate(){
            long now=Stopwatch.GetTimestamp(),total=TransferLimits.Download.Bytes;
            double seconds=(now-rateStamp)/(double)Stopwatch.Frequency;
            if(seconds>=0.65){
                double speed=Math.Max(0,total-bytesAt)/seconds;
                down=speed<1?"":speed<1024?speed.ToString("0")+Lang.T(" Б/с"," B/s"):
                    speed>=1048576?(speed/1048576).ToString("0.#")+Lang.T(" МиБ/с", " MiB/s"):(speed/1024).ToString("0")+Lang.T(" КиБ/с", " KiB/s");
                bytesAt=total;rateStamp=now;
            }
            return down;
        }
        const string DeliveryTarget = "#delivery";
        internal bool OpenActivity(){
            var dir=activityTarget;
            var file=noticeFile;
            activityTarget=noticeFile=null;
            if(host==null||storage==null||storage.Offline)return false;
            if(file!=null){Locate(new ActivityEntry{Path=file,Action="create"},true);return true;}
            if(dir==null)return false;
            if(dir==DeliveryTarget){Go("delivery");return true;}
            if(!Directory.Exists(dir))return false;
            Program.Open(dir);return true;
        }
        bool locating;
        void Locate(ActivityEntry entry){Locate(entry,false);}
        async void Locate(ActivityEntry entry,bool result){
            var live=feed==null?null:feed.Latest;
            if(locating||host==null||storage==null||storage.Offline||live==null||lastSeen==null||
                lastSeen.Policy!=live.Policy||(!result&&!lastSeen.Display.Contains(entry)))return;
            var origin=fs;
            string policy=lastSeen.Policy;
            string file=entry.LocalTarget(p.drive,fs.View);
            if(file==null)return;
            locating=true;
            try{
                if(result)storage.RefreshPaths(new[]{entry.Destination});
                var target=await System.Threading.Tasks.Task.Run(delegate{
                    if(!entry.Sending&&entry.Action!="delete"&&(File.Exists(file)||Directory.Exists(file)))return file;
                    var parent=Path.GetDirectoryName(file);
                    return Directory.Exists(parent)?parent:null;
                });
                live=feed==null?null:feed.Latest;
                if(exiting||fs!=origin||live==null||live.Policy!=policy||storage.Offline)return;
                if(target==null){Note("Veldisk",Lang.T("Папка перемещена или недоступна.", "The folder has moved or is unavailable."));return;}
                // Never execute the file, including shortcuts and executables.
                string args=(target==file?"/select,":"")+"\""+target+"\"";
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),args){UseShellExecute=false});
            }catch(Exception){Note("Veldisk",Lang.T("Не удалось показать файл в Проводнике.", "Could not show the file in Explorer."));}
            finally{locating=false;}
        }
        void PollActivity(){
            var snapshot=feed==null?null:feed.Latest;
            if(storage==null||storage.Offline||snapshot==null){lastSeen=null;activityTarget=noticeFile=null;return;}
            var previous=lastSeen;
            if(previous==snapshot)return;
            lastSeen=snapshot;
            if(previous==null||previous.Policy!=snapshot.Policy){
                if(previous!=null){StopInbox();StartInbox();}
                activityTarget=noticeFile=null;return;
            }
            if(snapshot.Items.Length==0||previous.Items.Length!=0&&snapshot.Items[0].Seq==previous.Items[0].Seq)return;
            if(notices==null||(notices.muted&1)!=0)return;
            if(NotifyWatched(previous,snapshot))return;
            if(DateTime.UtcNow<toastAfter||editing)return;
            long last=previous.Items.Length==0?0:previous.Items[0].Seq;
            var hits=snapshot.Items.Where(item=>item.Seq>last&&item.User!=p.username&&!Muted(item.Path)&&notices.ActivityAlert(item,false)).ToArray();
            if(hits.Length==0)return;
            var first=hits[0];
            string shown=fs.View.Show(String.IsNullOrEmpty(first.To)?first.Path:first.To).Replace('/','\\');
            var path=p.drive+":"+shown;
            string label=first.User+" "+first.Text+" "+shown.Substring(shown.LastIndexOf('\\')+1);
            if(hits.Length>1)label+=Lang.T(" · ещё ", " · more ")+(hits.Length-1);
            Note("Veldisk · "+shown.TrimStart('\\').Split('\\')[0],label);
            try{activityTarget=Path.GetDirectoryName(path);}
            catch(ArgumentException){activityTarget=noticeFile=null;}
            catch(IOException){activityTarget=noticeFile=null;}
            toastAfter=DateTime.UtcNow.AddSeconds(4);
        }
    }
}
