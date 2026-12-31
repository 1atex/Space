using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class Dashboard {
        SendQueue outbox;
        internal bool SendingBusy{get{return outbox!=null&&outbox.Busy;}}
        void StartSending(){
            StopSending();
            try{outbox=new SendQueue(p);}catch(Exception){Note("Space Drop","Не удалось прочитать очередь на этом ПК.");}
        }
        void StopSending(){
            if(outbox!=null)outbox.Stop();
            outbox=null;
        }
        void ShowSend(string path){
            if(editing||exiting)return;
            if(outbox==null||storage==null||storage.Offline){Note("Space Drop","Сначала подключитесь к диску.");return;}
            editing=true;
            try{
                if(path!=null){
                    using(var dialog=new SendPanel(outbox,SendQueue.Inspect(p,path)))dialog.ShowDialog();
                }else{
                    using(var dialog=new SendManager(outbox))dialog.ShowDialog();
                }
            }catch(Exception e){MessageBox.Show(e is IOException?e.Message:"Не удалось открыть файл.","Space Drop");}
            finally{editing=false;}
        }
    }

    internal sealed class SendPanel:Surface {
        readonly SendQueue queue;
        readonly FileInfo file;
        readonly ComboBox lifetime;
        readonly NumericUpDown cap;
        readonly TextBox password,link;
        readonly CheckBox once;
        readonly Button create,close;
        readonly Label status;
        bool busy;
        internal SendPanel(SendQueue owner,FileInfo source):base(626){
            queue=owner;file=source;Text="Space Drop · Отправить файл";
            LabelAt("Space Drop",23,103,397,39,17,true);
            LabelAt(file.Name,25,147,398,27,11,true);
            LabelAt(VersionInfo.Bytes(file.Length)+"  ·  "+file.DirectoryName,25,174,397,23,9);
            LabelAt("Срок ссылки",25,214,177,24,9);
            LabelAt("Скачиваний · 0 без лимита",220,214,203,24,9);
            lifetime=new ComboBox{Bounds=new Rectangle(26,242,179,30),DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName="Срок ссылки"};
            lifetime.Items.AddRange(new[]{"1 час","Сутки","Неделя","Без срока"});lifetime.SelectedIndex=1;
            cap=new NumericUpDown{Bounds=new Rectangle(223,242,198,30),Maximum=10000,Minimum=0,BackColor=secondary,ForeColor=ink,AccessibleName="Лимит скачиваний"};
            once=new CheckBox{Bounds=new Rectangle(26,282,396,28),Text="Удалить после первого скачивания",ForeColor=ink};
            once.CheckedChanged+=delegate{cap.Enabled=!once.Checked&&!busy&&link.Text.Length==0;};
            LabelAt("Пароль · необязательно",25,320,393,23,9);
            password=new TextBox{Bounds=new Rectangle(26,347,396,29),UseSystemPasswordChar=true,MaxLength=64,AccessibleName="Пароль ссылки"};
            status=LabelAt("Любой со ссылкой сможет скачать файл. Ссылка появится сразу, ещё до окончания отправки.",25,389,397,70,10);
            link=new TextBox{Bounds=new Rectangle(26,466,396,28),Visible=false,ReadOnly=true,AccessibleName="Ссылка на файл"};
            LabelAt("Оставьте Space запущенным до конца загрузки.",25,505,397,31,9);
            Controls.AddRange(new Control[]{lifetime,cap,once,password,link});
            create=Btn("Создать и скопировать",26,557,264,true);
            close=Btn("Отмена",302,557,120);
            close.DialogResult=DialogResult.Cancel;CancelButton=close;
            create.Click+=delegate{CreateLink();};
            FormClosing+=delegate(object sender,FormClosingEventArgs e){if(e.CloseReason==CloseReason.UserClosing&&busy)e.Cancel=true;};
        }
        internal static bool Copy(string url){
            try{Clipboard.SetText(url);return true;}catch(Exception){return false;}
        }
        async void CreateLink(){
            if(busy)return;
            if(link.Text.Length==0){
                int hours=new[]{1,24,168,0}[lifetime.SelectedIndex],limit=(int)cap.Value;
                string pass=password.Text;bool first=once.Checked;
                busy=true;
                lifetime.Enabled=cap.Enabled=once.Enabled=password.Enabled=create.Enabled=close.Enabled=false;
                status.ForeColor=muted;status.Text="Создаём ссылку на сервере…";
                try{
                    var item=await Task.Run(()=>queue.Create(file,hours,limit,first,pass));
                    if(IsDisposed)return;
                    password.Clear();link.Text=item.Link(queue.Owner);link.Visible=true;
                    create.Text="Скопировать ещё раз";close.Text="Готово";
                }catch(Exception e){
                    if(!IsDisposed){
                        status.Text=e is IOException?e.Message:"Не удалось создать ссылку. Проверьте файл и подключение.";
                        status.ForeColor=error;lifetime.Enabled=once.Enabled=password.Enabled=true;cap.Enabled=!first;
                    }
                    return;
                }finally{busy=false;if(!IsDisposed)create.Enabled=close.Enabled=true;}
            }
            bool copied=Copy(link.Text);
            status.ForeColor=copied?ink:error;
            status.Text=copied?"Ссылка в буфере обмена. Её уже можно отправить. Получатель увидит ход загрузки.":"Выделите ссылку ниже и нажмите Ctrl+C.";
            if(!copied){link.Focus();link.SelectAll();}
        }
    }
    internal sealed class SendManager:Surface{
        readonly SendQueue queue;
        readonly ExplorerList links;
        readonly Timer timer=new Timer{Interval=1400};
        readonly Label state;
        readonly Button copy,remove,create,refresh;
        bool pending,wasBusy;
        SendItem Selected{get{return links.SelectedItem as SendItem;}}
        internal SendManager(SendQueue owner):base(595){
            queue=owner;Text="Space Drop · Ссылки";
            LabelAt("Space Drop",24,106,210,39,17,true);
            create=Btn("Отправить файл",238,104,184,true);
            LabelAt("Мои ссылки",25,162,200,25,10,true);
            refresh=Btn("Обновить",285,157,137);
            refresh.Height=31;
            links=new ExplorerList("Мои ссылки",199,218,o=>((SendItem)o).name,o=>{
                var x=(SendItem)o;
                string s=queue.Status(x.id);
                return String.IsNullOrEmpty(s)?x.Description():s;
            });
            Controls.Add(links);
            state=LabelAt("Получаем список…",24,424,399,58,9);
            copy=Btn("Скопировать ссылку",26,484,226,true);
            remove=Btn("Закрыть ссылку",264,484,158);
            var done=Btn("Готово",26,537,396);done.DialogResult=DialogResult.Cancel;CancelButton=done;
            links.SelectedIndexChanged+=delegate{UpdateActions();};
            create.Click+=delegate{
                using(var dialog=new OpenFileDialog{Title="Выберите локальный файл",CheckFileExists=true,Multiselect=false,RestoreDirectory=true}){
                    if(dialog.ShowDialog()!=DialogResult.OK)return;
                    try{using(var createLink=new SendPanel(queue,SendQueue.Inspect(queue.Owner,dialog.FileName)))createLink.ShowDialog();}
                    catch(Exception ex){state.Text=ex is IOException?ex.Message:"Не удалось открыть локальный файл.";return;}
                }
                LoadLinks();
            };
            copy.Click+=delegate{
                if(Selected==null)return;
                state.Text=SendPanel.Copy(Selected.Link(queue.Owner))?"Ссылка в буфере обмена.":"Не удалось скопировать ссылку.";
            };
            refresh.Click+=delegate{if(Selected!=null)queue.Retry(Selected.id);LoadLinks();};
            remove.Click+=delegate{Revoke();};
            timer.Tick+=delegate{
                bool current=queue.Busy;
                if(current)links.Invalidate();
                if(wasBusy&&!current&&!pending)LoadLinks();
                wasBusy=current;
            };
            Shown+=delegate{timer.Start();LoadLinks();};
            FormClosed+=delegate{timer.Stop();timer.Dispose();};
        }
        void UpdateActions(){
            create.Enabled=refresh.Enabled=!pending;
            copy.Enabled=remove.Enabled=!pending&&Selected!=null;
            refresh.Text=Selected!=null&&!String.IsNullOrEmpty(queue.Status(Selected.id))?"Повторить":"Обновить";
        }
        async void LoadLinks(){
            if(pending)return;
            string keep=Selected==null?null:Selected.id;
            pending=true;UpdateActions();
            try{
                var items=await Task.Run(()=>queue.List());
                if(IsDisposed)return;
                links.Items.Clear();links.Items.AddRange(items);
                if(items.Length>0)links.SelectedIndex=Math.Max(0,Array.FindIndex(items,x=>x.id==keep));
                state.Text=items.Length==0?"Пока нет ссылок. Выберите локальный файл для отправки.":"После закрытия ссылки файл удаляется из Space Drop. Исходник останется на вашем ПК.";
            }catch(Exception e){if(!IsDisposed)state.Text=e is IOException?e.Message:"Не удалось получить список.";}
            finally{pending=false;if(!IsDisposed)UpdateActions();}
        }
        async void Revoke(){
            var item=Selected;if(item==null||pending)return;
            if(MessageBox.Show("Закрыть ссылку и удалить копию «"+item.name+"» с сервера?","Space Drop",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            pending=true;UpdateActions();
            try{await Task.Run(()=>queue.Revoke(item.id));}
            catch(Exception e){if(!IsDisposed)state.Text=e is IOException?e.Message:"Не удалось закрыть ссылку.";return;}
            finally{pending=false;if(!IsDisposed)UpdateActions();}
            if(!IsDisposed)LoadLinks();
        }
    }
}
