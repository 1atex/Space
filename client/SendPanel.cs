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
            try{outbox=new SendQueue(p);}catch(Exception){Note("Veldisk Drop",Lang.T("Не удалось прочитать очередь на этом ПК.", "Could not read the queue on this PC."));}
        }
        void StopSending(){
            if(outbox!=null)outbox.Stop();
            outbox=null;
        }
        void ShowSend(string path){
            if(editing||exiting)return;
            if(outbox==null||storage==null||storage.Offline){Note("Veldisk Drop",Lang.T("Сначала подключитесь к диску.", "Connect the drive first."));return;}
            editing=true;
            try{
                if(path!=null){
                    using(var dialog=new SendPanel(outbox,SendQueue.Inspect(p,path)))dialog.ShowDialog();
                }else{
                    using(var dialog=new SendManager(outbox))dialog.ShowDialog();
                }
            }catch(Exception e){MessageBox.Show(e is IOException?e.Message:Lang.T("Не удалось открыть файл.", "Could not open file."),"Veldisk Drop");}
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
            queue=owner;file=source;Text=Lang.T("Veldisk Drop · Отправить файл", "Veldisk Drop · Send file");
            LabelAt("Veldisk Drop",23,103,397,39,17,true);
            LabelAt(file.Name,25,147,398,27,11,true);
            LabelAt(VersionInfo.Bytes(file.Length)+"  ·  "+file.DirectoryName,25,174,397,23,9);
            LabelAt(Lang.T("Срок ссылки", "Expires in"),25,214,177,24,9);
            LabelAt(Lang.T("Скачиваний · 0 без лимита", "Downloads · 0 unlimited"),220,214,203,24,9);
            lifetime=new SpaceChoice{Bounds=new Rectangle(26,242,179,30),DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName=Lang.T("Срок ссылки", "Expires in")};
            lifetime.Items.AddRange(new[]{Lang.T("1 час", "1 hour"),Lang.T("Сутки", "1 day"),Lang.T("Неделя", "1 week"),Lang.T("Без срока", "Never")});lifetime.SelectedIndex=1;
            cap=new SpaceNumber{Bounds=new Rectangle(223,242,198,30),Maximum=10000,Minimum=0,BackColor=secondary,ForeColor=ink,AccessibleName=Lang.T("Лимит скачиваний", "Download limit")};
            once=new SpaceToggle{Bounds=new Rectangle(26,282,396,28),Text=Lang.T("Удалить после первого скачивания", "Delete after first download"),ForeColor=ink};
            once.CheckedChanged+=delegate{cap.Enabled=!once.Checked&&!busy&&link.Text.Length==0;};
            LabelAt(Lang.T("Пароль · необязательно", "Password · optional"),25,320,393,23,9);
            password=new TextBox{Bounds=new Rectangle(26,347,396,29),UseSystemPasswordChar=true,MaxLength=64,AccessibleName=Lang.T("Пароль ссылки", "Link password")};
            status=LabelAt(Lang.T("Любой со ссылкой сможет скачать файл. Ссылка появится сразу, ещё до окончания отправки.", "Anyone with the link can download this file. You get a link before the upload finishes."),25,389,397,70,10);
            link=new TextBox{Bounds=new Rectangle(26,466,396,28),Visible=false,ReadOnly=true,AccessibleName=Lang.T("Ссылка на файл", "File link")};
            LabelAt(Lang.T("Оставьте Veldisk запущенным до конца загрузки.", "Keep Veldisk running until the upload finishes."),25,505,397,31,9);
            Controls.AddRange(new Control[]{lifetime,cap,once,password,link});
            create=Btn(Lang.T("Создать и скопировать", "Create and copy"),26,557,264,true);
            close=Btn(Lang.T("Отмена", "Cancel"),302,557,120);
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
                status.ForeColor=muted;status.Text=Lang.T("Создаём ссылку на сервере…", "Creating link on the server…");
                try{
                    var item=await Task.Run(()=>queue.Create(file,hours,limit,first,pass));
                    if(IsDisposed)return;
                    password.Clear();link.Text=item.Link(queue.Owner);link.Visible=true;
                    create.Text=Lang.T("Скопировать ещё раз", "Copy again");close.Text=Lang.T("Готово", "Ready");
                }catch(Exception e){
                    if(!IsDisposed){
                        status.Text=e is IOException?e.Message:Lang.T("Не удалось создать ссылку. Проверьте файл и подключение.", "Could not create link. Check the file and your connection.");
                        status.ForeColor=error;lifetime.Enabled=once.Enabled=password.Enabled=true;cap.Enabled=!first;
                    }
                    return;
                }finally{busy=false;if(!IsDisposed)create.Enabled=close.Enabled=true;}
            }
            bool copied=Copy(link.Text);
            status.ForeColor=copied?ink:error;
            status.Text=copied?Lang.T("Ссылка в буфере обмена. Её уже можно отправить. Получатель увидит ход загрузки.", "Link copied. Share it now so the recipient can see upload progress."):Lang.T("Выделите ссылку ниже и нажмите Ctrl+C.", "Select the link below and press Ctrl+C.");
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
            queue=owner;Text=Lang.T("Veldisk Drop · Ссылки", "Veldisk Drop · Links");
            LabelAt("Veldisk Drop",24,106,210,39,17,true);
            create=Btn(Lang.T("Отправить файл", "Send file"),238,104,184,true);
            LabelAt(Lang.T("Мои ссылки", "My links"),25,162,200,25,10,true);
            refresh=Btn(Lang.T("Обновить", "Refresh"),285,157,137);
            refresh.Height=31;
            links=new ExplorerList(Lang.T("Мои ссылки", "My links"),199,218,o=>((SendItem)o).name,o=>{
                var x=(SendItem)o;
                string s=queue.Status(x.id);
                return String.IsNullOrEmpty(s)?x.Description():s;
            });
            Controls.Add(links);
            state=LabelAt(Lang.T("Получаем список…", "Loading links…"),24,424,399,58,9);
            copy=Btn(Lang.T("Скопировать ссылку", "Copy link"),26,484,226,true);
            remove=Btn(Lang.T("Закрыть ссылку", "Revoke link"),264,484,158);
            var done=Btn(Lang.T("Готово", "Ready"),26,537,396);done.DialogResult=DialogResult.Cancel;CancelButton=done;
            links.SelectedIndexChanged+=delegate{UpdateActions();};
            create.Click+=delegate{
                using(var dialog=new OpenFileDialog{Title=Lang.T("Выберите локальный файл", "Choose a local file"),CheckFileExists=true,Multiselect=false,RestoreDirectory=true}){
                    if(dialog.ShowDialog()!=DialogResult.OK)return;
                    try{using(var createLink=new SendPanel(queue,SendQueue.Inspect(queue.Owner,dialog.FileName)))createLink.ShowDialog();}
                    catch(Exception ex){state.Text=ex is IOException?ex.Message:Lang.T("Не удалось открыть локальный файл.", "Could not open the local file.");return;}
                }
                LoadLinks();
            };
            copy.Click+=delegate{
                if(Selected==null)return;
                state.Text=SendPanel.Copy(Selected.Link(queue.Owner))?Lang.T("Ссылка в буфере обмена.", "Link copied to clipboard."):Lang.T("Не удалось скопировать ссылку.", "Could not copy link.");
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
            refresh.Text=Selected!=null&&!String.IsNullOrEmpty(queue.Status(Selected.id))?Lang.T("Повторить", "Retry"):Lang.T("Обновить", "Refresh");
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
                state.Text=items.Length==0?Lang.T("Пока нет ссылок. Выберите локальный файл для отправки.", "No links yet. Choose a local file to send."):Lang.T("После закрытия ссылки файл удаляется из Veldisk Drop. Исходник останется на вашем ПК.", "Revoking a link removes the file from Veldisk Drop. The original stays on your PC.");
            }catch(Exception e){if(!IsDisposed)state.Text=e is IOException?e.Message:Lang.T("Не удалось получить список.", "Could not load list.");}
            finally{pending=false;if(!IsDisposed)UpdateActions();}
        }
        async void Revoke(){
            var item=Selected;if(item==null||pending)return;
            if(MessageBox.Show(Lang.T("Закрыть ссылку и удалить копию «", "Revoke link and remove «")+item.name+Lang.T("» с сервера?", "» from the server?"),"Veldisk Drop",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            pending=true;UpdateActions();
            try{await Task.Run(()=>queue.Revoke(item.id));}
            catch(Exception e){if(!IsDisposed)state.Text=e is IOException?e.Message:Lang.T("Не удалось закрыть ссылку.", "Could not revoke link.");return;}
            finally{pending=false;if(!IsDisposed)UpdateActions();}
            if(!IsDisposed)LoadLinks();
        }
    }
}
