using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed class VersionInfo {
        public string id {get;set;}
        public long at {get;set;}
        public long expiresAt {get;set;}
        public string action {get;set;}
        public long size {get;set;}
        public string username {get;set;}
        internal static string Bytes(long bytes){
            string[] unit={Lang.T("Б", "B"),Lang.T("КиБ", "KiB"),Lang.T("МиБ", "MiB"),Lang.T("ГиБ", "GiB"),Lang.T("ТиБ", "TiB")};
            int i=0;double n=bytes;
            while(n>=1024&&i<unit.Length-1){n/=1024;i++;}
            return n.ToString("0.##")+" "+unit[i];
        }
        internal string Date{get{return DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString("dd.MM.yyyy   HH:mm:ss");}}
        internal string Summary{get{return Date+"     ·     "+Bytes(size);}}
        internal string Reason{get{return (action=="delete"?Lang.T("До удаления", "Before deletion"):action=="snapshot"?Lang.T("Снимок", "Snapshot"):Lang.T("До замены", "Before replacement"))+"   ·   "+username;}}
        internal string Expiry{get{return DateTimeOffset.FromUnixTimeMilliseconds(expiresAt).LocalDateTime.ToString("dd.MM.yyyy HH:mm");}}
        internal bool Valid(){
            long key;
            return Int64.TryParse(id,out key)&&key>0&&size>=0&&at>=0&&expiresAt>=at&&expiresAt<=253402300799999L&&
                !String.IsNullOrEmpty(username)&&username.Length<=255&&!username.Any(Char.IsControl);
        }
    }
    internal static class VersionApi {
        internal sealed class Page { public VersionInfo[] items {get;set;} }
        internal sealed class Result { public bool ok {get;set;} public string path {get;set;} }
        internal static VersionInfo[] List(Profile profile,string path){
            var response=CollabApi.Call<Page>(profile,"versions?path="+Uri.EscapeDataString(path));
            if(response==null||response.items==null||response.items.Length>100||response.items.Any(x=>x==null||!x.Valid()))
                throw new IOException(Lang.T("Сервер не вернул список версий.", "The server did not return a version list."));
            return response.items;
        }
        internal static bool Accepted(string path,Result result){
            return result!=null&&result.ok&&ActivitySnapshot.Valid(result.path)&&
                path.LastIndexOf('/')>0&&String.Equals(result.path.Substring(0,result.path.LastIndexOf('/')),
                    path.Substring(0,path.LastIndexOf('/')),StringComparison.OrdinalIgnoreCase);
        }
        internal static string Recover(Profile profile,string path,string id){
            var result=CollabApi.Call<Result>(profile,"recover-version",new {id=id,path=path});
            if(!Accepted(path,result))throw new IOException(Lang.T("Проверьте папку в Проводнике. Сервер не подтвердил путь копии.", "Check the folder in Explorer. The server did not confirm the copy's path."));
            return result.path;
        }
    }
    internal sealed class VersionPanel:Surface {
        readonly Func<VersionInfo[]> listVersions;
        readonly Func<string,string> restore;
        readonly ExplorerList versions;
        readonly Button confirm,back;
        readonly Label status;
        bool busy;
        internal string Restored{get;private set;}
        internal bool Reveal{get;private set;}
        internal VersionPanel(string path,Func<VersionInfo[]> load,Func<string,string> recover):base(555){
            Text=Lang.T("Предыдущие версии · Veldisk", "Previous versions · Veldisk");
            listVersions=load;restore=recover;
            LabelAt(Lang.T("Предыдущие версии", "Previous versions"),24,101,402,41,16,true);
            int split=path.LastIndexOf('\\');
            LabelAt(path.Substring(split+1),26,143,396,24,10,true);
            LabelAt(split>0?path.Substring(0,split):"",26,167,396,24,9);
            versions=new ExplorerList(Lang.T("Копии на сервере", "Server copies"),196,216,
                x=>((VersionInfo)x).Summary,x=>((VersionInfo)x).Reason);
            Controls.Add(versions);
            status=LabelAt(Lang.T("Загружаем версии…", "Loading versions…"),26,419,396,64,9);
            confirm=Btn(Lang.T("Восстановить копию", "Restore copy"),26,492,245,true);
            confirm.Enabled=false;
            back=Btn(Lang.T("Закрыть", "Close"),279,492,143);
            back.DialogResult=DialogResult.Cancel;CancelButton=back;
            versions.SelectedIndexChanged+=delegate{Selected();};
            confirm.Click+=delegate{Confirm();};
            Shown+=delegate{LoadVersions();};
            FormClosing+=delegate(object sender,FormClosingEventArgs e){
                if(busy&&e.CloseReason==CloseReason.UserClosing)e.Cancel=true;
            };
        }
        void Selected(){
            var item=versions.SelectedItem as VersionInfo;
            confirm.Enabled=item!=null&&!busy;
            if(item==null)return;
            status.ForeColor=muted;
            status.Text=Lang.T("Копия доступна до ", "Copy available until ")+item.Expiry+Lang.T(".\r\nТекущий файл останется на месте.", ".\r\nThe current file stays in place.");
        }
        async void LoadVersions(){
            try{
                var items=await Task.Run(listVersions);
                if(IsDisposed||Disposing)return;
                versions.Items.AddRange(items);
                if(items.Length==0){
                    status.Text=Lang.T("Для этого пути пока нет сохранённых копий. Они появляются при замене и удалении файла.", "No copies for this path yet. Copies appear after replacement or deletion.");
                    return;
                }
                versions.SelectedIndex=0;
                versions.Focus();
            }catch(Exception e){
                if(IsDisposed||Disposing)return;
                Failed(e,Lang.T("Не удалось получить предыдущие версии.", "Could not load previous versions."));
            }
        }
        void Failed(Exception e,string fallback){
            status.ForeColor=error;
            status.Text=e is IOException?e.Message:fallback;
        }
        async void Confirm(){
            if(busy)return;
            if(Restored!=null){Reveal=true;Close();return;}
            var item=versions.SelectedItem as VersionInfo;
            if(item==null)return;
            if(MessageBox.Show(this,Lang.T("Восстановить версию от ", "Restore version from ")+item.Date+" ("+VersionInfo.Bytes(item.size)+")?\r\n\r\n"+
                Lang.T("Копия появится в той же папке. Её увидят все, у кого есть доступ к папке. Текущий файл сохранится.", "A copy will appear in the same folder for everyone with folder access. The current file stays in place."),
                Lang.T("Восстановление копии", "Restore copy"),MessageBoxButtons.YesNo,MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;
            confirm.Enabled=back.Enabled=versions.Enabled=false;
            status.ForeColor=muted;status.Text=Lang.T("Создаём отдельную копию на сервере…", "Creating a separate copy on the server…");
            try{
                var dest=await Task.Run(()=>restore(item.id));
                if(IsDisposed||Disposing)return;
                Restored=dest;
                status.ForeColor=ink;
                status.Text=Lang.T("Копия создана\r\n", "Copy created\r\n")+dest.Substring(dest.LastIndexOf('/')+1);
                confirm.Text=Lang.T("Показать в Проводнике", "Show in Explorer");
            }catch(Exception e){
                if(IsDisposed||Disposing)return;
                versions.Enabled=true;
                Failed(e,Lang.T("Не удалось подтвердить восстановление. Перед повтором проверьте папку.", "Could not confirm the restore. Check the folder before retrying."));
            }finally{
                busy=false;
                if(!IsDisposed&&!Disposing)confirm.Enabled=back.Enabled=true;
            }
        }
    }
}
