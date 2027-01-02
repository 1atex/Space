using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed class Notice {
        public long id {get;set;}
        public long at {get;set;}
        public int kind {get;set;}
        public string title {get;set;}
        public string detail {get;set;}
        public string path {get;set;}
        internal bool IsDelivery { get { return kind==32 && String.IsNullOrEmpty(path) &&
            title!=null && title.StartsWith("Veldisk Delivery",StringComparison.Ordinal); } }
        internal string Time {get{return DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString("dd.MM · HH:mm");}}
    }
    internal sealed class NoticePage {
        public Notice[] items {get;set;}
        public Notice ready {get;set;}
        public Notice file {get;set;}
        public bool filePrefs {get;set;}
        public long seen {get;set;}
        public int muted {get;set;}
        public int unread {get;set;}
        public bool more {get;set;}
        public string cursor {get;set;}
        internal bool ActivityAlert(ActivityEntry item,bool watch){
            if((muted&1)!=0)return false;
            if(!filePrefs||item.Dir||item.Action!="create")return true;
            return watch&&(muted&128)!=0;
        }
        bool Fresh(Notice n,long after){
            return n!=null&&n.kind!=1&&(muted&n.kind)==0&&n.id>seen&&n.id>after;
        }
        internal Notice Popup(long previous){
            if(Fresh(file,previous)&&file.kind==64)return file;
            if(Fresh(ready,previous)&&ready.kind==32)return ready;
            if(Fresh(file,previous)&&file.kind==128)return file;
            var top=items==null||items.Length==0?null:items[0];
            return Fresh(top,previous)?top:null;
        }
        internal string Revision {
            get{return cursor!=null&&cursor.Length==64&&cursor.All(Uri.IsHexDigit)?cursor:"0";}
        }
        internal NoticePage Summary(){
            if(items.Length<=1)return this;
            return new NoticePage{seen=seen,unread=unread,muted=muted,filePrefs=filePrefs,
                items=new[]{items[0]},more=true};
        }
    }
    internal sealed partial class DrivePanel {
        bool unread;
        internal void Badge(int count){
            bool on=count>0;
            if(on==unread)return;
            unread=on;
            Alerts.AccessibleName=on?Lang.T("Есть новые уведомления", "New notifications"):Lang.T("Центр уведомлений", "Notification center");
            hints.SetToolTip(Alerts,Alerts.AccessibleName);Alerts.Invalidate();
        }
        void DrawBadge(object sender,PaintEventArgs e){
            if(!unread)return;
            int w=Alerts.Width/4;
            e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using(var brush=new SolidBrush(Color.FromArgb(255,132,90)))e.Graphics.FillEllipse(brush,Alerts.Width-w-2,2,w,w);
        }
    }
    internal sealed class NoticeOptions:Surface {
        readonly CheckBox[] options;
        internal int Mask {get{int n=0;for(int i=0;i<options.Length;i++)if(!options[i].Checked)n|=1<<i;return n;}}
        internal NoticeOptions(int mask,bool files=true):base(files?556:484){
            LabelAt(Lang.T("Что показывать", "What to show"),26,107,237,42,16,true);
            var all=Btn("",265,107,157);
            string[] labels={
                Lang.T("Изменения файлов и папок", "File and folder changes"),
                Lang.T("Участники и доступ", "Members and access"),
                Lang.T("Ошибки передачи", "Transfer errors"),
                Lang.T("Скачивания по ссылке", "Link downloads"),
                Lang.T("Мало места в папке", "Low folder space"),
                Lang.T("Готовность папок","Folder ready"),
                Lang.T("Файлы для меня","Files for me"),
                Lang.T("Все новые файлы","All new files")
            };
            var order=files?new[]{6,7,5,0,1,2,3,4}:new[]{0,1,2,3,4,5};
            options=new CheckBox[order.Length];
            int y=161;
            foreach(int i in order){
                options[i]=new SpaceToggle{Checked=(mask&(1<<i))==0,Bounds=new Rectangle(28,y,392,32),Text=labels[i]};
                Controls.Add(options[i]);y+=36;
            }
            int off=(1<<order.Length)-1;
            Action refresh=()=>all.Text=Mask==off?Lang.T("Включить все","Turn all on"):Lang.T("Отключить все","Turn all off");
            foreach(var option in options)option.CheckedChanged+=delegate{refresh();};
            all.Click+=delegate{
                bool enable=Mask==off;
                foreach(var option in options)option.Checked=enable;
            };
            refresh();
            LabelAt(Lang.T("Для этого аккаунта на всех устройствах", "Applies to this account on all devices"),26,y+1,398,27,9).ForeColor=muted;
            Btn(Lang.T("Отмена", "Cancel"),26,y+45,185).DialogResult=DialogResult.Cancel;
            Btn(Lang.T("Сохранить", "Save"),221,y+45,201,true).DialogResult=DialogResult.OK;
        }
    }
    internal sealed class NotificationCenter:Surface {
        readonly ExplorerList rows;
        readonly Label summary;
        readonly Button read,older,latest,options;
        NoticePage page;
        internal Action<long,object> Request;
        internal Action<Notice> Open;
        internal bool Archive;
        internal NotificationCenter():base(624){
            LabelAt(Lang.T("Уведомления", "Notifications"),25,105,390,36,16,true);
            summary=LabelAt(Lang.T("Загрузка…", "Loading…"),26,142,398,26,10);
            rows=new ExplorerList(Lang.T("События", "Activity"),178,324,o=>{
                var n=(Notice)o;return (n.id>page.seen?"●  ":"")+n.title;
            },o=>{var n=(Notice)o;return n.Time+"   "+(String.IsNullOrEmpty(n.detail)?n.path:n.detail);});
            Controls.Add(rows);
            rows.DoubleClick+=delegate{ShowItem();};
            rows.KeyDown+=delegate(object s,KeyEventArgs e){if(e.KeyCode==Keys.Enter){e.Handled=true;ShowItem();}};
            latest=Btn(Lang.T("Свежие", "Latest"),26,514,106);older=Btn(Lang.T("Раньше", "Older"),140,514,105);options=Btn(Lang.T("Настроить", "Settings"),253,514,169);
            read=Btn(Lang.T("Прочитать все", "Mark all as read"),26,566,396,true);
            latest.Click+=delegate{Request(0,null);};
            older.Click+=delegate{Request(page.items.Last().id,null);};
            read.Click+=delegate{Request(0,new{action="read",through=page.items[0].id.ToString()});};
            options.Click+=delegate{
                using(var dialog=new NoticeOptions(page.muted,page.filePrefs)){
                    if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                    string mask=dialog.Mask.ToString();
                    if(page.filePrefs)Request(0,new{action="mute",mask,filePrefs=true});
                    else Request(0,new{action="mute",mask});
                }
            };
            Busy(true);
        }
        void ShowItem(){
            var n=rows.SelectedItem as Notice;
            if(n!=null&&Open!=null)Open(n);
        }
        internal void Busy(bool busy){
            latest.Enabled=!busy;
            older.Enabled=options.Enabled=read.Enabled=false;
            if(!busy&&page!=null){
                older.Enabled=page.more&&rows.Items.Count>0;
                options.Enabled=true;read.Enabled=!Archive&&page.unread>0&&rows.Items.Count>0;
            }
        }
        internal void Error(){summary.Text=Lang.T("Нет связи с сервером. Нажмите «Свежие».", "Server unavailable. Select “Latest” to retry.");Busy(false);}
        internal void Render(NoticePage value,bool archive){
            var selected=rows.SelectedItem as Notice;
            int top=rows.TopIndex;
            bool same=page!=null&&archive==Archive&&page.items.Length>0&&value.items.Length>0&&page.items[0].id==value.items[0].id;
            page=value;Archive=archive;
            summary.Text=archive?Lang.T("Архив за последние 30 дней", "Last 30 days"):page.items.Length==0?Lang.T("Здесь пока нет событий", "No activity yet"):page.unread==0?Lang.T("Всё прочитано", "All caught up"):Lang.T("Новых событий · ", "New events · ")+(page.unread>=100?"99+":page.unread.ToString());
            rows.BeginUpdate();
            try{
                rows.Items.Clear();rows.Items.AddRange(page.items);
                if(selected!=null)rows.SelectedIndex=Array.FindIndex(page.items,n=>n.id==selected.id);
                if(rows.Items.Count>0)rows.TopIndex=same?Math.Max(0,Math.Min(rows.Items.Count-1,top)):0;
            }finally{rows.EndUpdate();}
            Busy(false);
        }
    }
    internal sealed partial class Dashboard {
        NotificationCenter inbox;
        NoticePage notices;
        DateTime inboxDue;
        bool inboxBusy,inboxFailed;
        int inboxGeneration;
        void StartInbox(){inboxDue=DateTime.MinValue;}
        void StopInbox(){
            inboxGeneration++;inboxBusy=inboxFailed=false;notices=null;
            if(inbox!=null)inbox.Close();inbox=null;
        }
        void ShowInbox(){
            if(editing||exiting||storage==null)return;
            editing=true;
            try{
                using(var form=new NotificationCenter()){
                    inbox=form;
                    form.Open=n=>{
                        if(n.IsDelivery){form.Close();Go("delivery");}
                        else if(n.kind==32&&fs!=null&&Shortcuts.Visible(n.path,fs.View)!=null)OpenReady(n.path);
                        else if(!String.IsNullOrEmpty(n.path)&&ActivitySnapshot.Valid(n.path))
                            Locate(new ActivityEntry{Path=n.path,Action="create"},true);
                        else MessageBox.Show(form,n.detail+"\n"+n.Time,n.title,MessageBoxButtons.OK,MessageBoxIcon.Information);
                    };
                    form.Request=FetchInbox;
                    form.Shown+=delegate{if(inboxBusy)form.Busy(true);else FetchInbox(0,null);};
                    form.ShowDialog();
                }
            }finally{inbox=null;editing=false;}
        }
        void PollInbox(){
            if(exiting||storage==null||storage.Offline||inboxBusy)return;
            bool failed=!String.IsNullOrEmpty(storage.Error);
            if(!failed)inboxFailed=false;
            if(inbox!=null&&inbox.Archive)return;
            if(failed&&!inboxFailed&&DateTime.UtcNow>=inboxRetry){inboxFailed=true;FetchInbox(0,new{action="failed"});}
            else if(DateTime.UtcNow>=inboxDue)FetchInbox(0,null);
        }
        DateTime inboxRetry;
        async void FetchInbox(long before,object data){
            if(inboxBusy||storage==null)return;
            int gen=inboxGeneration;var account=p;var target=inbox;
            bool compact=target==null&&before==0&&data==null;
            string cursor=compact?(notices==null?"0":notices.Revision):null;
            long previous=notices==null?-1:notices.items.Length==0?0:notices.items[0].id;
            bool reload=false;
            inboxBusy=true;if(inbox!=null)inbox.Busy(true);
            try{
                string op="notifications"+(before>0?"?before="+before:"");
                var value=await Task.Run(()=>CollabApi.Call<NoticePage>(account,op,data,cursor,previous));
                if(gen!=inboxGeneration||exiting)return;
                if(compact&&value==null){reload=inbox!=null;return;}
                if(value.items==null)value.items=new Notice[0];
                if(before==0){
                    var old=notices;notices=value.Summary();
                    if(old!=null&&inbox==null&&!editing&&!storage.Offline){
                        var top=value.Popup(previous);
                        if(top!=null){
                            bool upload=top.kind==64||top.kind==128;
                            if(upload&&(!ActivitySnapshot.Valid(top.path)||Muted(top.path)))return;
                            Note(top.title,top.detail);
                            if(upload)noticeFile=top.path;
                            if(top.IsDelivery)activityTarget=DeliveryTarget;
                            else if(top.kind==32&&fs!=null){
                                var shown=Shortcuts.Visible(top.path,fs.View);
                                if(shown!=null)activityTarget=p.drive+@":\"+shown;
                            }
                        }
                    }
                }
                if(inbox!=null){
                    if(compact||target!=inbox)reload=true;
                    else inbox.Render(value,before!=0);
                }
            }catch(Exception){
                if(gen==inboxGeneration){
                    if(data!=null){inboxFailed=false;inboxRetry=DateTime.UtcNow.AddMinutes(1);}
                    if(inbox!=null)inbox.Error();
                }
            }
            finally{
                if(gen==inboxGeneration){
                    inboxBusy=false;inboxDue=DateTime.UtcNow.AddSeconds(inbox==null?60:15);
                    if(reload&&inbox!=null)FetchInbox(0,null);
                }
            }
        }
    }
}
