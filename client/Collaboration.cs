using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;

namespace SpaceDrive {
    internal sealed partial class Dashboard {
        readonly string presenceId=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
        string[] announced=new string[0];
        bool announcing;
        DateTime renewAfter,retryAfter;
        string conflictNotice;
        DiskSearch search;
        string searchPolicy;

        void NotifyConflict(string path){ Interlocked.Exchange(ref conflictNotice,path); }
        void ResetCollaboration(){
            if(search!=null)search.Close();
            announced=new string[0];
            retryAfter=DateTime.MinValue;
            Interlocked.Exchange(ref conflictNotice,null);
        }
        void PollCollaboration(){
            var now=DateTime.UtcNow;
            var live=feed==null?null:feed.Latest;
            if(search!=null && (live==null||storage==null||storage.Offline||live.Policy!=searchPolicy))search.Close();
            if(host==null||fs==null||storage==null||storage.Offline)return;
            var conflict=Interlocked.Exchange(ref conflictNotice,null);
            if(conflict!=null){
                string shown=fs.View.Show(conflict).TrimStart('/').Replace('/','\\');
                Note(Lang.T("Сохранены обе версии", "Both versions saved"),shown);
                try{activityTarget=Path.GetDirectoryName(p.drive+@":\"+shown);}catch(Exception){activityTarget=null;}
            }
            if(announcing||now<retryAfter)return;
            var raw=fs.EditingPaths();
            if(raw.Length==0&&announced.Length==0)return;
            var paths=raw.Where(x=>ActivitySnapshot.Valid(x)&&Encoding.UTF8.GetByteCount(x)<=1500&&
                 !x.Substring(x.LastIndexOf('/')+1).StartsWith("~$",StringComparison.Ordinal)&&!x.EndsWith(".tmp",StringComparison.OrdinalIgnoreCase))
                 .Distinct().OrderBy(x=>x,StringComparer.Ordinal).Take(16).ToArray();
            if((paths.Length==0||now<renewAfter)&&paths.SequenceEqual(announced))return;
            Announce(paths);
        }
        async void Announce(string[] paths){
            var origin=fs;
            var account=p;
            announcing=true;
            try{
                await Task.Run(()=>CollabApi.Call<object>(account,"editing",new{session=presenceId,paths=paths}));
                if(origin==fs){announced=paths;renewAfter=DateTime.UtcNow.AddSeconds(20);}
            }catch(Exception){if(origin==fs)retryAfter=DateTime.UtcNow.AddSeconds(15);}
            finally{announcing=false;}
        }
        void SearchDisk(){
            if(search!=null&&!search.IsDisposed){search.Activate();return;}
            var live=feed==null?null:feed.Latest;
            if(host==null||storage==null||storage.Offline||live==null){Note("Veldisk",Lang.T("Для поиска дождитесь подключения к диску.", "Wait for the drive to connect before searching."));return;}
            searchPolicy=live.Policy;
            var window=search=new DiskSearch(p,fs.View,delegate(ActivityEntry hit){
                var current=feed==null?null:feed.Latest;
                if(current==null||current.Policy!=searchPolicy||storage==null||storage.Offline)return;
                Locate(hit,true);
            });
            window.FormClosed+=delegate{if(search==window)search=null;};
            window.Show();window.Activate();
        }
    }
}
