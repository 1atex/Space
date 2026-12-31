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
        volatile string updateStatus="Автообновление включено";

        void StartCheck(bool manual){
            if(!Updater.ForServer(p.server)){
                if(manual)MessageBox.Show("Автообновление доступно только для сервера издателя этой сборки. Обновляйте приложение у своего доверенного издателя. Менять настройки сервера не требуется.","Space · Обновления");
                return;
            }
            if(Updater.Trial||exiting)return;
            if(manual)requested=true;
            if(checking!=null)return;
            if(readyVersion!=null){
                requested=false;
                if(storage!=null&&storage.Busy){Note("Space "+readyVersion,"Сначала дождитесь окончания передач.");return;}
                readyAfter=DateTime.UtcNow;
                return;
            }
            string server=p.server;
            Installation.UpdateState="checking";
            updateStatus="Проверяем обновления…";
            checking=Task.Run(delegate{
                string version=Updater.Check(server);
                if(version!=null){
                    Installation.UpdateState="downloading";
                    updateStatus="Скачиваем Space "+version+"…";
                    Updater.Download(server,version);
                }
                return version;
            });
        }
        void FailedCheck(Exception ex){
            readyVersion=null;
            Installation.UpdateState="failed";
            updateStatus="Не удалось обновить · Повторить";
            nextCheck=DateTime.UtcNow.AddMinutes(30);
            if(requested)MessageBox.Show(ex is InvalidOperationException?ex.Message:
                "Обновление не установлено. Проверьте соединение и подпись выпуска на сервере. Текущая версия продолжает работать.",
                "Space · Обновления",MessageBoxButtons.OK,MessageBoxIcon.Information);
            requested=false;
        }
        void PollUpdates(){
            if(exiting||starting)return;
            if(!Updater.ForServer(p.server)){Installation.UpdateState="manual";return;}
            if(Updater.Trial){Installation.UpdateState="trial";return;}
            bool blocked=SendingBusy||(transfers!=null&&!transfers.IsDisposed&&transfers.PowerArmed)||editing;
            if(blocked&&checking==null){
                if(readyVersion!=null){
                    Installation.UpdateState="deferred";
                    updateStatus="Обновим после завершения работы";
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
                    updateStatus="Обновлений нет · Проверить";
                    if(requested)Note("Space "+Installation.Version,"Установлена актуальная версия.");
                }else{
                    Installation.UpdateState="ready";
                    readyAfter=now.AddSeconds(12);
                    updateStatus="Готова версия "+readyVersion;
                    Note("Загружена Space "+readyVersion,"Когда файлы будут закрыты и очередь опустеет, диск переподключится автоматически.");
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
                updateStatus=lan!=null&&lan.Active?"Обновим после сеанса локальной сети":"Обновим после передачи файлов";
                readyAfter=now.AddSeconds(8);
                return;
            }
            if(sharing||menu!=null&&menu.Visible){
                Installation.UpdateState="deferred";
                updateStatus="Обновим после закрытия меню";
                return;
            }
            if(now<readyAfter)return;
            if(!fs.ReserveUpdate()){
                Installation.UpdateState="files";
                readyAfter=now.AddSeconds(5);
                updateStatus="Закройте файлы для обновления";
                return;
            }
            try{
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
