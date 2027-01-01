using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class Dashboard {
        DateTime nextCheck=DateTime.MinValue,readyAfter;
        Task<string> checking;
        string readyVersion;
        bool requested;
        volatile string updateStatus=Lang.T("Автообновление включено", "Auto-update on");

        void StartCheck(bool manual){
            if(!Updater.ForServer(p.server)){
                if(manual)MessageBox.Show(Lang.T("Автообновление доступно только для сервера издателя этой сборки. Обновляйте приложение у своего доверенного издателя. Менять настройки сервера не требуется.", "Automatic updates are available only on this build's publisher server. Get updates from your trusted publisher. No server settings need changing."),Lang.T("Veldisk · Обновления", "Veldisk · Updates"));
                return;
            }
            if(Updater.Trial||exiting)return;
            if(manual)requested=true;
            if(checking!=null)return;
            if(readyVersion!=null){
                requested=false;
                if(storage!=null&&storage.Busy){Note("Veldisk "+readyVersion,Lang.T("Сначала дождитесь окончания передач.", "Wait for transfers to finish first."));return;}
                readyAfter=DateTime.UtcNow;
                return;
            }
            string server=p.server;
            Installation.UpdateState="checking";
            updateStatus=Lang.T("Проверяем обновления…", "Checking for updates…");
            checking=Task.Run(delegate{
                string version=Updater.Check(server);
                if(version!=null){
                    Installation.UpdateState="downloading";
                    updateStatus=Lang.T("Скачиваем Veldisk ", "Downloading Veldisk ")+version+"…";
                    Updater.Download(server,version);
                }
                return version;
            });
        }
        void FailedCheck(Exception ex){
            readyVersion=null;
            Installation.UpdateState="failed";
            updateStatus=Lang.T("Не удалось обновить · Повторить", "Update failed · Retry");
            nextCheck=DateTime.UtcNow.AddMinutes(30);
            if(requested)MessageBox.Show(ex is InvalidOperationException?ex.Message:
                Lang.T("Обновление не установлено. Проверьте соединение и подпись выпуска на сервере. Текущая версия продолжает работать.", "Could not install this update. Check your connection and the server's release signature. The current version will keep running."),
                Lang.T("Veldisk · Обновления", "Veldisk · Updates"),MessageBoxButtons.OK,MessageBoxIcon.Information);
            requested=false;
        }
        void PollUpdates(){
            if(exiting||starting)return;
            if(!Updater.ForServer(p.server)){Installation.UpdateState="manual";return;}
            if(Updater.Trial){Installation.UpdateState="trial";return;}
            bool blocked=migration!=null||SendingBusy||(transfers!=null&&!transfers.IsDisposed&&transfers.PowerArmed)||editing;
            if(blocked&&checking==null){
                if(readyVersion!=null){
                    Installation.UpdateState="deferred";
                    updateStatus=Lang.T("Обновим после завершения работы", "Will update when idle");
                }
                return;
            }
            DateTime now=DateTime.UtcNow;
            if(checking!=null){
                if(!checking.IsCompleted)return;
                var task=checking;checking=null;
                if(task.IsFaulted){FailedCheck(task.Exception.GetBaseException());return;}
                if(task.IsCanceled){Installation.UpdateState="idle";return;}
                nextCheck=now.AddHours(6);
                readyVersion=task.Result;
                if(readyVersion==null){
                    Installation.UpdateState="idle";
                    updateStatus=Lang.T("Обновлений нет · Проверить", "Up to date · Check again");
                    if(requested)Note("Veldisk "+Installation.Version,Lang.T("Установлена актуальная версия.", "You're up to date."));
                }else{
                    Installation.UpdateState="ready";
                    readyAfter=now.AddSeconds(12);
                    updateStatus=Lang.T("Готова версия ", "Update ready · ")+readyVersion;
                    Note(Lang.T("Загружена Veldisk ", "Downloaded Veldisk ")+readyVersion,Lang.T("Когда файлы будут закрыты и очередь опустеет, диск переподключится автоматически.", "The drive will reconnect automatically once you close all files and the queue is empty."));
                }
                requested=false;
            }
            if(blocked)return;
            if(readyVersion==null){
                if(now>=nextCheck)StartCheck(false);
                return;
            }
            if(host==null||storage==null||fs==null||storage.Busy||(offline!=null&&offline.Busy)||(lan!=null&&lan.Active)){
                Installation.UpdateState=host==null||storage==null||fs==null?"deferred":"transfer";
                updateStatus=lan!=null&&lan.Active?Lang.T("Обновим после сеанса локальной сети", "Will update after local sharing"):Lang.T("Обновим после передачи файлов", "Will update after transfers");
                readyAfter=now.AddSeconds(8);
                return;
            }
            if(DesktopApp.IsOpen){
                Installation.UpdateState="deferred";
                updateStatus=Lang.T("Закройте окно Veldisk для обновления", "Close the Veldisk window to update");
                return;
            }
            if(sharing||menu!=null&&menu.Visible){
                Installation.UpdateState="deferred";
                updateStatus=Lang.T("Обновим после закрытия меню", "Will update when the menu closes");
                return;
            }
            if(now<readyAfter)return;
            if(!fs.ReserveUpdate()){
                Installation.UpdateState="files";
                readyAfter=now.AddSeconds(5);
                updateStatus=Lang.T("Закройте файлы для обновления", "Close files to update");
                return;
            }
            try{
                DesktopApp.Close();
                Updater.Apply();
                exiting=true;
                ExitThread();
            }catch(Exception e){
                fs.ReleaseUpdate();
                FailedCheck(e);
            }
        }
    }
}
