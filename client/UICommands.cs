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
                    case ExplorerBridge.Verb.Delivery:
                        if(!folder||storage.Offline||!storage.CanWrite(path))return;
                        long pendingBytes;
                        if(storage.FolderPending(path,out pendingBytes)!=0){
                            Note("Veldisk Delivery",Lang.T("Дождитесь загрузки всех файлов папки и повторите.", "Wait for all files in this folder to upload and try again."));
                            ShowTransfers();
                            return;
                        }
                        Go("delivery",path);
                        return;
                    case ExplorerBridge.Verb.OpenApp:Go(folder?"files":"browse-file",path);return;
                    case ExplorerBridge.Verb.Web:Web(folder?"files":"browse-file",path);return;
                    case ExplorerBridge.Verb.Share:Go("share-file",path);return;
                    case ExplorerBridge.Verb.Properties:
                        if(bridge==null)return;
                        var labels=new[]{Lang.T("Нет связи", "Offline"),Lang.T("Только в облаке", "Online only"),Lang.T("Идёт передача", "Transferring"),Lang.T("Приостановлено", "Paused"),Lang.T("Проверьте передачу или офлайн-копию", "Check transfer or offline copy"),Lang.T("В очереди", "Queued"),Lang.T("На этом ПК", "On this PC"),Lang.T("Редактирует ", "Editing · ")+EditorFor(path),Lang.T("Часть файла в кеше", "Partially cached")};
                        MessageBox.Show(fs.View.Show(path).TrimStart('/').Replace('/','\\')+"\n\n"+labels[bridge.State(path,folder)]+"\n"+
                            (storage.CanWrite(path)?Lang.T("Чтение и запись", "Read and write"):Lang.T("Только чтение", "Read-only"))+"\n"+(storage.Offline?Lang.T("Нет подключения", "Disconnected"):Lang.T("Подключено к ", "Connected to ")+p.server),Lang.T("Свойства Veldisk", "Veldisk properties"),MessageBoxButtons.OK,MessageBoxIcon.Information);
                        return;
                    case ExplorerBridge.Verb.Favorite:ToggleFavorite(path);return;
                    case ExplorerBridge.Verb.Watch:ShowWatches(path,folder);return;
                    case ExplorerBridge.Verb.NotifyFile:
                        if(folder||storage.Offline||!storage.CanWrite(path))return;
                        if(storage.LinkState(path)!=1){
                            Note("Veldisk",Lang.T("Дождитесь загрузки файла и повторите.", "Wait for the upload to finish and try again."));
                            ShowTransfers();
                        }else Go("send-file",path);
                        return;
                    case ExplorerBridge.Verb.NotifyReady:if(folder)QueueReadyFolder(path);return;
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
                string title=free?Lang.T("Освободить место", "Free up space"):automatic?Lang.T("Автоматический кеш", "Automatic cache"):Lang.T("Только в облаке", "Online only");
                string visible=fs.View.Show(path).TrimStart('/').Replace('/','\\');
                bool pinned=store.Pins.Any(k=>String.Equals(k,path,StringComparison.OrdinalIgnoreCase)||
                        k.StartsWith(path+"/",StringComparison.OrdinalIgnoreCase));
                string effect=free?Lang.T("Локальные копии будут удалены. Режим автоматического кеша сохранится.", "Local copies will be removed. Automatic caching will stay enabled."):
                    automatic?Lang.T("Veldisk будет сохранять на этом ПК часто используемые файлы.", "Veldisk will keep frequently used files on this PC."):
                    Lang.T("Локальные копии будут удалены. Файлы останутся на сервере.", "Local copies will be removed. Files stay on the server.");
                if(pinned)effect+=Lang.T("\r\nЗакрепление папки и всех её подпапок будет снято.", "\r\nThis folder and all subfolders will be unpinned.");
                editing=true;
                try{
                    if(MessageBox.Show(title+Lang.T(" для «", " for «")+visible+"»?\r\n\r\n"+effect,title,MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                    await Task.Run(delegate{if(free)store.FreeSpace(path);else store.SetAutomatic(path,automatic);});
                    if(!exiting&&store==offline){
                        if(storage.Offline)fs.View=new WorkspaceView(store.Folders,store.Owner);
                        Note(title,visible);
                    }
                }finally{editing=false;}
            }catch(Exception e){
                if(!exiting)MessageBox.Show(e.Message,"Veldisk",MessageBoxButtons.OK,MessageBoxIcon.Information);
            }
        }
    }
}
