using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    // The existing active profile remains the only launch target. Saved records
    // are read on demand and bind each credential to its original origin.
    internal static class ProfileList {
        static readonly byte[] Purpose=Encoding.UTF8.GetBytes("SpaceDrive/remembered-accounts/v1");
        internal const int Limit=16;
        internal static bool Same(Profile a,Profile b){
            return String.Equals(a.server,b.server,StringComparison.OrdinalIgnoreCase)&&a.username==b.username;
        }
        internal static List<Profile> Read(string file,Profile active){
            var result=new List<Profile>{active};
            if(!File.Exists(file))return result;
            if(new FileInfo(file).Length>1<<20)throw new InvalidDataException();
            byte[] raw=ProtectedData.Unprotect(File.ReadAllBytes(file),Purpose,DataProtectionScope.CurrentUser);
            try{
                var profiles=Program.Json.Deserialize<Profile[]>(Encoding.UTF8.GetString(raw));
                if(profiles==null||profiles.Length>Limit)throw new InvalidDataException();
                foreach(var p in profiles){
                    p.Validate();
                    if(!result.Any(x=>Same(x,p)))result.Add(p);
                }
            }finally{Array.Clear(raw,0,raw.Length);}
            return result;
        }
        internal static void Save(string file,List<Profile> profiles,Profile next){
            var all=new[]{next}.Concat(profiles.Where(x=>!Same(x,next))).ToArray();
            if(all.Length>Limit)throw new IOException(Lang.T("Сохранено 16 подключений. Уберите один аккаунт из списка.", "16 connections saved. Remove an account first."));
            foreach(var p in all)p.Validate();
            var raw=Encoding.UTF8.GetBytes(Program.Json.Serialize(all));
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                var bytes=ProtectedData.Protect(raw,Purpose,DataProtectionScope.CurrentUser);
                if(bytes.Length>1<<20)throw new InvalidDataException();
                using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    stream.Write(bytes,0,bytes.Length);
                    stream.Flush(true);
                }
                if(File.Exists(file))File.Replace(temp,file,null);
                else File.Move(temp,file);
            }finally{
                Array.Clear(raw,0,raw.Length);
                if(File.Exists(temp))File.Delete(temp);
            }
        }
    }

    internal sealed class ServerChooser:Surface {
        readonly ExplorerList rows;
        readonly Button use,forget;
        internal Profile Selected;
        internal ServerChooser(string file,List<Profile> saved):base(552){
            LabelAt(Lang.T("Серверы и аккаунты", "Servers and accounts"),25,106,400,40,16,true);
            LabelAt(Lang.T("Одновременно работает один диск. У каждого аккаунта своя очередь и свой кеш.", "One drive can be active at a time. Each account has its own queue and cache."),26,147,394,48);
            rows=new ExplorerList(Lang.T("Сохранённые подключения", "Saved connections"),201,216,
                x=>((Profile)x).server,x=>((Profile)x).username+(x==saved[0]?Lang.T("    ·    Текущий диск", "    ·    Current drive"):""));
            Controls.Add(rows);
            rows.Items.AddRange(saved.Cast<object>().ToArray());
            forget=Btn(Lang.T("Забыть", "Forget"),26,432,124);
            use=Btn(Lang.T("Подключить", "Connect"),160,432,262,true);
            Btn(Lang.T("Добавить сервер или аккаунт", "Add server or account"),26,488,396).Click+=delegate{
                Selected=null;DialogResult=DialogResult.OK;
            };
            rows.SelectedIndexChanged+=delegate{use.Enabled=forget.Enabled=rows.SelectedIndex>0;};
            rows.SelectedIndex=saved.Count>1?1:0;
            use.Click+=delegate{if(rows.SelectedIndex>0){Selected=(Profile)rows.SelectedItem;DialogResult=DialogResult.OK;}};
            rows.DoubleClick+=delegate{if(use.Enabled)use.PerformClick();};
            AcceptButton=use;
            forget.Click+=delegate{
                var old=rows.SelectedItem as Profile;
                if(old==null||old==saved[0])return;
                if(MessageBox.Show(this,Lang.T("Забыть вход ", "Forget account ")+old.username+Lang.T(" на ", " on ")+old.server+Lang.T("?\nКеш и очередь на ПК останутся. Для отзыва устройства откройте его настройки на сайте.", "?\nThis PC will keep the cache and queue. Revoke the device in the web settings."),
                    "Veldisk",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                try{
                    int n=rows.SelectedIndex;
                    LanShare.ForgetTrust(old.Cache());
                    ProfileList.Save(file,saved.Where(x=>x!=old).ToList(),saved[0]);
                    saved.Remove(old);rows.Items.RemoveAt(n);
                    rows.SelectedIndex=Math.Min(n,saved.Count-1);
                }catch(Exception){MessageBox.Show(this,Lang.T("Не удалось обновить список подключений.", "Could not update the connection list."),"Veldisk");}
            };
        }
    }

    internal sealed partial class Dashboard {
        bool SwitchBusy(){
            return starting||exiting||MovingFiles||Updater.Trial||checking!=null||sharing||SendingBusy||
                (transfers!=null&&!transfers.IsDisposed&&transfers.PowerArmed)||
                (storage!=null&&storage.Busy)||(lan!=null&&lan.Busy)||(offline!=null&&offline.Busy);
        }
        async void Profiles(){
            if(editing||exiting)return;
            if(SwitchBusy()){Note(Lang.T("Подключения", "Connections"),Lang.T("Дождитесь окончания передачи или обновления и отмените выключение ПК, если оно запланировано.", "Wait for transfers or updates to finish and cancel any scheduled shutdown."));return;}
            editing=true;
            try{
                var file=Path.Combine(Program.Root,"accounts.bin");
                var saved=ProfileList.Read(file,p);
                Profile next;
                using(var chooser=new ServerChooser(file,saved)){
                    if(chooser.ShowDialog()!=DialogResult.OK)return;
                    next=chooser.Selected;
                }
                if(next==null){
                    next=new Profile{server="",username="",drive=p.drive};
                    using(var welcome=new Welcome(next,false,true))
                        if(welcome.ShowDialog()!=DialogResult.OK)return;
                }else{
                    // Verify a remembered account before disconnecting a working drive.
                    try{
                        var account=await Task.Run(delegate{
                            string password=Program.Reveal(next.secret);
                            var result=AccountApi.Fetch(next.server,next.username,password,false);
                            new Dav(next.server,next.username,password).List("/");
                            return result;
                        });
                        next.Apply(account);
                    }catch(UnauthorizedAccessException){
                        using(var login=new Welcome(next,true))if(login.ShowDialog()!=DialogResult.OK)return;
                    }
                }
                if(exiting)return;
                next.drive=p.drive;next.Validate();
                if(SwitchBusy()||(fs!=null&&!fs.ReserveUpdate())){
                    MessageBox.Show(Lang.T("Закройте файлы на диске и дождитесь завершения всех передач. Текущий диск подключён.", "Close files on the drive and wait for all transfers to finish. Your current drive is still connected."),"Veldisk");
                    return;
                }
                try{
                    ProfileList.Save(file,saved,next);
                    Program.Save(next);
                }catch{if(fs!=null)fs.ReleaseUpdate();throw;}
                DesktopApp.Close();
                if(panel!=null)panel.Close();
                Unmount();
                p=next;warning="";wasBusy=false;
                readyVersion=null;requested=false;
                updates=new UpdateSchedule();retry=DateTime.MinValue;
                Installation.UpdateState=Updater.ForServer(p.server)?"idle":"manual";
                updateStatus=updates.IdleLabel();
                firstOpen=true;
                Mount();
            }catch(Exception e){
                if(!exiting)MessageBox.Show(e is IOException||e is UnauthorizedAccessException?e.Message:Lang.T("Не удалось переключить подключение. Проверьте соединение и список аккаунтов.", "Could not switch connections. Check your connection and account list."),"Veldisk");
            }finally{editing=false;}
        }
    }
}
