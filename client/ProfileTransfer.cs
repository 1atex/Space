using System;
using System.IO;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace SpaceDrive {
    // Purpose-built DTO. Never serialize a Profile or its encrypted credential.
    internal sealed class PortableProfileData {
        public sealed class Address {
            public string Server, Username;
            public override string ToString(){return Username+"  ·  "+Server;}
            internal bool Matches(Profile p){return p.username==Username&&String.Equals(p.server,Server,StringComparison.OrdinalIgnoreCase);}
        }
        public string Format;
        public Address[] Accounts;
        public string Drive,Language;
        public string[] Favorites,Offline;
        public int CacheGiB,Upload,Download,BufferMiB,Start,End,ScheduleUp,ScheduleDown;
        public bool DataSaver;
        const int MaxBytes=1024*1024;
        internal static PortableProfileData Capture(Profile p,OfflineStore local,Shortcuts shortcuts,Profile[] profiles){
            return new PortableProfileData{
                Format="space-preferences/1",Accounts=profiles.Select(x=>new Address{Server=x.server,Username=x.username}).ToArray(),
                Drive=p.drive,Language=Lang.English?"en":"ru",Favorites=shortcuts.Favorites.ToArray(),Offline=local.Pins,
                CacheGiB=local.LimitGiB,DataSaver=local.DataSaver,Upload=TransferLimits.NormalUpload,Download=TransferLimits.NormalDownload,
                BufferMiB=TransferLimits.CacheMiB,Start=TransferLimits.StartMinute,End=TransferLimits.FinishMinute,
                ScheduleUp=TransferLimits.ScheduledUpload,ScheduleDown=TransferLimits.ScheduledDownload
            };
        }
        static bool Rate(int rate,bool down){return TransferLimits.Rates.Contains(rate)&&(!down||rate==0||rate>=1024);}
        internal void Validate(){
            if(Format!="space-preferences/1"||Accounts==null||Accounts.Length<1||Accounts.Length>ProfileList.Limit||
               Drive==null||Drive.Length!=1||Drive[0]<'D'||Drive[0]>'Z'||(Language!="ru"&&Language!="en")||
               CacheGiB<1||CacheGiB>1024||Favorites==null||Offline==null||Favorites.Length>16||Offline.Length>1024||
               !Rate(Upload,false)||!Rate(Download,true)||!Rate(ScheduleUp,false)||!Rate(ScheduleDown,true)||
               !TransferLimits.Sizes.Contains(BufferMiB)||Start< -1||Start>=1440||End<0||End>=1440||Start==End||
               Favorites.Concat(Offline).Any(x=>!ActivitySnapshot.Valid(x)||x=="/"))throw new InvalidDataException();
            foreach(var a in Accounts){
                if(a==null||String.IsNullOrEmpty(a.Username)||a.Username.Length>63||
                   !System.Text.RegularExpressions.Regex.IsMatch(a.Username,@"\A[a-z0-9][a-z0-9_-]*\z"))throw new InvalidDataException();
                AccountApi.Validate(a.Server,a.Username);
            }
        }
        internal static PortableProfileData Read(string file){
            using(var f=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read)){
                if(f.Length>MaxBytes)throw new InvalidDataException();
                using(var text=new StreamReader(f,new UTF8Encoding(false,true))){
                    var data=new JavaScriptSerializer{RecursionLimit=6,MaxJsonLength=MaxBytes}.Deserialize<PortableProfileData>(text.ReadToEnd());
                    if(data==null)throw new InvalidDataException();
                    data.Validate();
                    return data;
                }
            }
        }
        internal void Write(string file){
            Validate();
            byte[] data=Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(this));
            if(data.Length>MaxBytes)throw new InvalidDataException();
            string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                using(var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    f.Write(data,0,data.Length);f.Flush(true);
                }
                if(File.Exists(file))File.Replace(tmp,file,null);
                else File.Move(tmp,file);
            }finally{if(File.Exists(tmp))File.Delete(tmp);}
        }
        internal string Summary(){
            return Accounts[0]+"\r\n"+Lang.T("Избранное","Favorites")+" · "+Favorites.Length+
                "    "+Lang.T("Офлайн","Offline")+" · "+Offline.Length+"    "+Lang.T("Кеш","Cache")+" · "+CacheGiB+
                Lang.T(" ГиБ"," GiB")+"    "+Language.ToUpperInvariant();
        }
    }

    internal sealed class PortableProfilePicker:Surface {
        internal int Selected;
        internal PortableProfilePicker(PortableProfileData data):base(523){
            LabelAt(Lang.T("Выберите подключение","Choose a connection"),25,105,399,40,16,true);
            LabelAt(Lang.T("Проверьте адрес сервера перед входом. Пароль потребуется заново.",
                "Check the server address before signing in. Sign in again on this PC."),25,150,398,51,10);
            var list=Choices(Lang.T("Подключения","Connections"),new Rectangle(26,209,395,124),38,false);
            foreach(var a in data.Accounts)list.Items.Add(a.ToString());
            var text=LabelAt("",25,339,398,83,9);
            list.SelectedIndexChanged+=delegate{
                Selected=list.SelectedIndex;
                text.Text=Selected==0?data.Summary()+"\r\n"+Lang.T("Настройки можно применить после входа.","You can apply settings after sign-in."):
                    Lang.T("Для дополнительного аккаунта перенесутся адрес и логин.","Only the server and username transfer for an additional account.");
            };
            list.SelectedIndex=0;
            var use=Btn(Lang.T("Продолжить","Continue"),26,435,395,true);
            use.Click+=delegate{if(list.SelectedIndex>=0)DialogResult=DialogResult.OK;};
        }
    }

    internal sealed class ProfileTransferWindow:Surface {
        internal const string Filter="Veldisk (*.space.json)|*.space.json|JSON (*.json)|*.json";
        internal ProfileTransferWindow(Profile p,OfflineStore local,Shortcuts shortcuts,Action<PortableProfileData> apply):base(465){
            LabelAt(Lang.T("Перенос настроек","Transfer settings"),25,105,395,40,16,true);
            LabelAt(p.username+"  ·  "+p.server,25,149,396,28,10,true);
            LabelAt(Lang.T("Файл содержит адреса и логины, лимиты скорости, язык, пути избранных и офлайн-папок активного аккаунта. Пароли, ключи и файлы с диска в него не попадут.",
                "The file includes server addresses and usernames, speed limits, language, favorites and offline folder paths for the active account. It excludes passwords, keys and file contents."),25,179,398,94,10);
            var save=Btn(Lang.T("Экспортировать настройки","Export settings"),26,282,395,true);
            var load=Btn(Lang.T("Импортировать настройки","Import settings"),26,334,395);
            LabelAt(Lang.T("На новом ПК выберите «Импорт настроек» на экране входа.","On a new PC, choose Import settings on the sign-in screen."),25,385,398,49,9);
            save.Click+=delegate{
                using(var d=new SaveFileDialog{FileName="Space.space.json",Filter=Filter,OverwritePrompt=true}){
                    if(d.ShowDialog(this)!=DialogResult.OK)return;
                    try{
                        var profiles=ProfileList.Read(Path.Combine(Program.Root,"accounts.bin"),p);
                        PortableProfileData.Capture(p,local,shortcuts,profiles.ToArray()).Write(d.FileName);
                        MessageBox.Show(this,Lang.T("Настройки сохранены. Храните файл в надёжном месте.","Settings saved. Keep the file in a safe place."),"Veldisk");
                    }catch(Exception){MessageBox.Show(this,Lang.T("Не удалось сохранить файл настроек.","Could not save settings."),"Veldisk");}
                }
            };
            load.Click+=delegate{
                using(var d=new OpenFileDialog{Filter=Filter}){
                    if(d.ShowDialog(this)!=DialogResult.OK)return;
                    try{apply(PortableProfileData.Read(d.FileName));}
                    catch(Exception){Invalid(this);}
                }
            };
        }
        internal static void Invalid(IWin32Window owner){
            MessageBox.Show(owner,Lang.T("Не удалось прочитать файл настроек Veldisk. Проверьте формат и версию.",
                "Could not read Veldisk settings. Check the file format and version."),"Veldisk");
        }
    }

    internal sealed partial class Dashboard {
        internal static PortableProfileData PendingSettings;
        void TransferProfiles(){
            if(offline==null||shortcuts==null||exiting){
                MessageBox.Show(Lang.T("Сначала подключите диск.","Connect the drive first."),"Veldisk");return;
            }
            using(var w=new ProfileTransferWindow(p,offline,shortcuts,ApplyPreferences))w.ShowDialog();
        }
        void ImportedSettings(){
            var data=PendingSettings;
            PendingSettings=null;
            if(data!=null)ApplyPreferences(data);
        }
        void ApplyPreferences(PortableProfileData data){
            if(!data.Accounts[0].Matches(p)||offline==null||shortcuts==null||storage==null||storage.Offline){
                MessageBox.Show(Lang.T("Подключите исходный аккаунт и повторите импорт.","Connect the original account and import again.")+"\r\n"+data.Accounts[0],"Veldisk");
                return;
            }
            var local=offline;
            var prompt=data.Summary()+"\r\n\r\n"+Lang.T("Обновить язык, кеш и ограничения скорости на этом ПК? Избранное будет дополнено. Закреплённые папки начнут скачиваться. Текущая буква подключённого диска не изменится.",
                "Apply language, cache size and speed limits on this PC? Favorites will be merged. Offline folders will start downloading. The mounted drive letter will stay the same.");
            if(MessageBox.Show(prompt,"Veldisk",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes||offline!=local||exiting)return;
            int skipped=0;
            try{
                local.SetLimit(data.CacheGiB);
                local.SetDataSaver(data.DataSaver);
                TransferLimits.Save(Program.Root,data.Upload,data.Download,data.BufferMiB,data.Start,data.End,data.ScheduleUp,data.ScheduleDown);
                if(!Lang.Save(Program.Root,data.Language=="en"))skipped++;
                foreach(var path in data.Favorites.Reverse()){
                    if(!local.Folders.Any(f=>path=="/"+f.name||path.StartsWith("/"+f.name+"/",StringComparison.Ordinal))){skipped++;continue;}
                    try{if(!shortcuts.Has(path))shortcuts.Toggle(path);}catch(IOException){skipped++;}
                }
                foreach(var path in data.Offline){
                    try{if(!local.Pins.Contains(path,StringComparer.OrdinalIgnoreCase))local.Pin(path);}catch(IOException){skipped++;}
                }
                MessageBox.Show(Lang.T("Настройки применены. Пропущено элементов","Settings applied. Skipped items")+" · "+skipped,"Veldisk");
            }catch(Exception){MessageBox.Show(Lang.T("Не все настройки применены. Проверьте лимит кеша и доступ к диску.","Some settings could not be applied. Check cache size and drive access."),"Veldisk");}
        }
    }
}
