using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class Dashboard {
        Shortcuts shortcuts;
        void LoadShortcuts(){
            shortcuts=null;
            try{shortcuts=Shortcuts.Load(p.Cache()+".shortcuts");}
            catch(Exception){Note("Veldisk",Lang.T("Не удалось прочитать избранное и подписки на этом ПК. Сохранённые данные оставлены без изменений.", "Could not read favorites and alerts on this PC. Saved data is unchanged."));}
        }
        bool IsFavorite(string path){return shortcuts!=null&&shortcuts.Has(path);}
        void ToggleFavorite(string path){
            if(shortcuts==null){Note("Veldisk",Lang.T("Избранное недоступно.", "Favorites unavailable."));return;}
            string label=Shortcuts.Visible(path,fs.View);
            if(label==null&&!shortcuts.Has(path))return;
            try{
                bool added=shortcuts.Toggle(path);
                Note(added?Lang.T("Добавлено в избранное", "Added to favorites"):Lang.T("Убрано из избранного", "Removed from favorites"),label??Lang.T("Папка без доступа", "Folder access denied"));
            }catch(Exception e){MessageBox.Show(e.Message,Lang.T("Избранное", "Favorites"),MessageBoxButtons.OK,MessageBoxIcon.Information);}
        }
        static string MenuPath(string label){
            if(label==null)return Lang.T("Папка без доступа", "Folder access denied");
            if(label.Length>58)label=label.Substring(0,20)+"…"+label.Substring(label.Length-34);
            return label.Replace("&","&&");
        }
        void AddFavoriteMenu(ContextMenuStrip target){
            bool enabled=host!=null&&fs!=null&&shortcuts!=null;
            var favorites=new ToolStripMenuItem(Lang.T("Избранное", "Favorites")){Enabled=enabled};
            target.Items.Add(favorites);
            if(enabled){
                var remove=new ToolStripMenuItem(Lang.T("Убрать из избранного", "Remove from favorites"));
                foreach(var path in shortcuts.Favorites){
                    var key=path;
                    var name=Shortcuts.Visible(key,fs.View);
                    if(name!=null)
                        favorites.DropDownItems.Add(MenuPath(name),null,delegate{OpenFavorite(key);}).ToolTipText=name;
                    remove.DropDownItems.Add(MenuPath(name),null,delegate{
                        if(fs!=null&&IsFavorite(key))ToggleFavorite(key);
                    });
                }
                if(favorites.DropDownItems.Count==0)
                    favorites.DropDownItems.Add(Lang.T("ПКМ по папке → Veldisk → В избранное", "Right-click a folder → Veldisk → Add to favorites")).Enabled=false;
                if(remove.DropDownItems.Count>0){
                    favorites.DropDownItems.Add(new ToolStripSeparator());
                    favorites.DropDownItems.Add(remove);
                }else remove.Dispose();
            }
            target.Items.Add(Lang.T("Подписки на файлы", "File alerts"),null,delegate{ShowWatches(null,true);}).Enabled=enabled;
        }
        void OpenFavorite(string path){OpenReady(path,true);}
        async void OpenReady(string path,bool favorite=false){
            if(fs==null||host==null||(favorite&&!IsFavorite(path)))return;
            var current=fs;
            var visible=Shortcuts.Visible(path,current.View);
            if(visible==null)return;
            string folder=p.drive+@":\"+visible;
            try{
                bool found=await Task.Run(()=>Directory.Exists(folder));
                if(exiting||fs!=current||(favorite&&!IsFavorite(path))||visible!=Shortcuts.Visible(path,current.View))return;
                if(!found){Note(Lang.T("Папка недоступна", "Folder unavailable"),Lang.T("Проверьте связь или путь в избранном.", "Check your connection or the saved folder path."));return;}
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe"),"\""+folder+"\""){UseShellExecute=false});
            }catch(Exception){Note("Veldisk",Lang.T("Проводник не открыл папку.", "Could not open the folder in Explorer."));}
        }
        void ShowWatches(string path,bool folder){
            if(editing||exiting||host==null||fs==null)return;
            if(shortcuts==null){Note("Veldisk",Lang.T("Подписки недоступны.", "Alerts unavailable."));return;}
            if(path!=null&&Shortcuts.Visible(path,fs.View)==null)return;
            editing=true;
            try{
                using(var dialog=new WatchPanel(shortcuts,fs.View,path,folder))dialog.ShowDialog();
            }finally{editing=false;}
        }
        bool NotifyWatched(ActivitySnapshot before,ActivitySnapshot after){
            if(shortcuts==null||shortcuts.Rules.Count==0||fs==null||exiting)return false;
            long previous=before.Items.Length==0?0:before.Items[0].Seq;
            int count=0;
            string first=null,author=null;
            foreach(var item in after.Items){
                if(item.Seq<=previous)break;
                if(String.Equals(item.User,p.username,StringComparison.OrdinalIgnoreCase)||!notices.ActivityAlert(item,true)||Muted(item.Path)||!shortcuts.Matches(item))continue;
                string path=Shortcuts.Visible(item.Destination,fs.View);
                if(path==null||path.LastIndexOf('\\')<0)continue;
                if(++count==1){first=path;author=item.User;}
            }
            if(first==null)return false;
            string label=author+" · "+first.Substring(first.LastIndexOf('\\')+1);
            Note(Lang.T("Veldisk · По подписке", "Veldisk · File alert"),label+(count>1?Lang.T("  ·  ещё ", "  ·  more ")+(count-1):""));
            activityTarget=p.drive+@":\"+first.Substring(0,first.LastIndexOf('\\'));
            toastAfter=DateTime.UtcNow.AddSeconds(4);
            return true;
        }
        void ShowVersions(string path){
            if(editing||exiting||fs==null||storage==null||storage.Offline||!storage.CanWrite(path))return;
            var shown=Shortcuts.Visible(path,fs.View);
            if(shown==null)return;
            editing=true;
            try{
                using(var guard=new Timer{Interval=750})
                using(var window=new VersionPanel(shown,
                    ()=>VersionApi.List(p,path),id=>VersionApi.Recover(p,path,id))){
                    guard.Tick+=delegate{
                        if(exiting||fs==null||storage==null||storage.Offline||
                            !storage.CanWrite(path)||shown!=Shortcuts.Visible(path,fs.View))window.Close();
                    };
                    guard.Start();
                    window.ShowDialog();
                    guard.Stop();
                    if(window.Restored==null||fs==null||storage==null||storage.Offline||!storage.CanWrite(path))return;
                    storage.RefreshPaths(new[]{window.Restored});
                    if(feed!=null)feed.RefreshNow();
                    if(!window.Reveal)return;
                    string item=Shortcuts.Visible(window.Restored,fs.View);
                    if(item==null)return;
                    var args="/select,\""+p.drive+@":\"+item+"\"";
                    Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "explorer.exe"),args){UseShellExecute=false});
                }
            }finally{editing=false;}
        }
    }
}
