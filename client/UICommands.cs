using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class Dashboard {
        void CacheSettings(){
            if(editing||exiting||fs==null||offline==null)return;
            editing=true;
            try{using(var dialog=new CachePanel(p.drive,fs,offline))dialog.ShowDialog();}
            finally{editing=false;}
        }

        string EditorFor(string path){
            var live=feed==null?null:feed.Latest;
            if(live==null||live.Editing==null||storage==null||storage.Offline)return null;
            var entry=live.Editing.FirstOrDefault(e=>String.Equals(e.Path,path,StringComparison.OrdinalIgnoreCase));
            return entry==null?null:entry.User;
        }
        async void RunCommand(ExplorerBridge.Verb op,string path,bool folder){
            if(editing||exiting||fs==null||offline==null||storage==null)return;
            try{
                switch(op){
                    case ExplorerBridge.Verb.Send:ShowSend(path);return;
                    case ExplorerBridge.Verb.Web:Go(folder?"files":"browse-file",path);return;
                    case ExplorerBridge.Verb.Share:Go("share-file",path);return;
                    case ExplorerBridge.Verb.Properties:
                        if(bridge==null)return;
                        var labels=new[]{"Нет связи","Только в облаке","Идёт передача","Приостановлено","Проверьте передачу или офлайн-копию","В очереди","На этом ПК","Редактирует "+EditorFor(path),"Часть файла в кеше"};
                        MessageBox.Show(fs.View.Show(path).TrimStart('/').Replace('/','\\')+"\n\n"+labels[bridge.State(path,folder)]+"\n"+
                            (storage.CanWrite(path)?"Чтение и запись":"Только чтение")+"\n"+(storage.Offline?"Нет подключения":"Подключено к "+p.server),"Свойства Space",MessageBoxButtons.OK,MessageBoxIcon.Information);
                        return;
                    case ExplorerBridge.Verb.Favorite:ToggleFavorite(path);return;
                    case ExplorerBridge.Verb.Watch:ShowWatches(path,folder);return;
                    case ExplorerBridge.Verb.Versions:ShowVersions(path);return;
                    case ExplorerBridge.Verb.Create:Go("shared-create");return;
                    case ExplorerBridge.Verb.Invite:Go("shared-invite",path);return;
                    case ExplorerBridge.Verb.Access:Go("shared-access",path);return;
                    case ExplorerBridge.Verb.History:if(p.owner)Go("file-history",path);return;
                    case ExplorerBridge.Verb.Request:if(p.owner)Go("request-files",path);return;
                    case ExplorerBridge.Verb.Link:
                        if(folder)Go("folder-link",path);
                        else if(storage.LinkState(path)==4)ShowTransfers();
                        else ShareFile(path);
                        return;
                    case ExplorerBridge.Verb.Pin:ShowOffline(path);return;
                }
                if(!folder)return;
                var store=offline;
                bool free=op==ExplorerBridge.Verb.Free,automatic=op==ExplorerBridge.Verb.Auto;
                if(!free&&!automatic&&op!=ExplorerBridge.Verb.Cloud)return;
                string title=free?"Освободить место":automatic?"Автоматический кеш":"Только в облаке";
                string visible=fs.View.Show(path).TrimStart('/').Replace('/','\\');
                bool pinned=store.Pins.Any(k=>String.Equals(k,path,StringComparison.OrdinalIgnoreCase)||
                        k.StartsWith(path+"/",StringComparison.OrdinalIgnoreCase));
                string effect=free?"Локальные копии будут удалены. Режим автоматического кеша сохранится.":
                    automatic?"Space будет сохранять на этом ПК часто используемые файлы.":
                    "Локальные копии будут удалены. Файлы останутся на сервере.";
                if(pinned)effect+="\r\nЗакрепление папки и всех её подпапок будет снято.";
                editing=true;
                try{
                    if(MessageBox.Show(title+" для «"+visible+"»?\r\n\r\n"+effect,title,MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                    await Task.Run(delegate{if(free)store.FreeSpace(path);else store.SetAutomatic(path,automatic);});
                    if(!exiting&&store==offline){
                        if(storage.Offline)fs.View=new WorkspaceView(store.Folders,store.Owner);
                        Note(title,visible);
                    }
                }finally{editing=false;}
            }catch(Exception e){
                if(!exiting)MessageBox.Show(e.Message,"Space",MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
        }
    }
}
