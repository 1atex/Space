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
        internal string Time {get{return DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString("dd.MM · HH:mm");}}
    }
    internal sealed class NoticePage {
        public Notice[] items {get;set;}
        public long seen {get;set;}
        public int muted {get;set;}
        public int unread {get;set;}
        public bool more {get;set;}
        public string cursor {get;set;}
        internal string Revision {
            get{return cursor!=null&&cursor.Length==64&&cursor.All(Uri.IsHexDigit)?cursor:"0";}
        }
        internal NoticePage Summary(){
            if(items.Length<=1)return this;
            return new NoticePage{seen=seen,unread=unread,muted=muted,
                items=new[]{items[0]},more=true};
        }
    }
    internal sealed partial class DrivePanel {
        bool unread;
        internal void Badge(int count){
            bool on=count>0;
            if(on==unread)return;
            unread=on;
            Alerts.AccessibleName=on?"Есть новые уведомления":"Центр уведомлений";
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
        readonly CheckBox[] options=new CheckBox[5];
        internal int Mask {get{int n=0;for(int i=0;i<5;i++)if(!options[i].Checked)n|=1<<i;return n;}}
        internal NoticeOptions(int mask):base(440){
            LabelAt("Что показывать",26,108,390,36,16,true);
            string[] labels={"Изменения файлов и папок","Участники и доступ","Ошибки передачи","Скачивания по ссылке","Мало места в папке"};
            for(int i=0;i<5;i++){
                options[i]=new CheckBox{Checked=(mask&(1<<i))==0,Bounds=new Rectangle(28,153+i*36,392,32),Text=labels[i]};
                Controls.Add(options[i]);
            }
            LabelAt("Для этого аккаунта на всех устройствах",26,334,398,27,9).ForeColor=muted;
            Btn("Отмена",26,378,185).DialogResult=DialogResult.Cancel;
            Btn("Сохранить",221,378,201,true).DialogResult=DialogResult.OK;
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
            LabelAt("Уведомления",25,105,390,36,16,true);
            summary=LabelAt("Загрузка…",26,142,398,26,10);
            rows=new ExplorerList("События",178,324,o=>{
                var n=(Notice)o;return (n.id>page.seen?"●  ":"")+n.title;
            },o=>{var n=(Notice)o;return n.Time+"   "+(String.IsNullOrEmpty(n.detail)?n.path:n.detail);});
            Controls.Add(rows);
            rows.DoubleClick+=delegate{ShowItem();};
            rows.KeyDown+=delegate(object s,KeyEventArgs e){if(e.KeyCode==Keys.Enter){e.Handled=true;ShowItem();}};
            latest=Btn("Свежие",26,514,106);older=Btn("Раньше",140,514,105);options=Btn("Настроить",253,514,169);
            read=Btn("Прочитать все",26,566,396,true);
            latest.Click+=delegate{Request(0,null);};
            older.Click+=delegate{Request(page.items.Last().id,null);};
            read.Click+=delegate{Request(0,new{action="read",through=page.items[0].id.ToString()});};
            options.Click+=delegate{
                using(var dialog=new NoticeOptions(page.muted)){
                    if(dialog.ShowDialog(this)==DialogResult.OK)Request(0,new{action="mute",mask=dialog.Mask.ToString()});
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
        internal void Error(){summary.Text="Нет связи с сервером. Нажмите «Свежие».";Busy(false);}
        internal void Render(NoticePage value,bool archive){
            var selected=rows.SelectedItem as Notice;
            int top=rows.TopIndex;
            bool same=page!=null&&archive==Archive&&page.items.Length>0&&value.items.Length>0&&page.items[0].id==value.items[0].id;
            page=value;Archive=archive;
            summary.Text=archive?"Архив за последние 30 дней":page.items.Length==0?"Здесь пока нет событий":page.unread==0?"Всё прочитано":"Новых событий · "+(page.unread>=100?"99+":page.unread.ToString());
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
                        if(!String.IsNullOrEmpty(n.path)&&ActivitySnapshot.Valid(n.path))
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
            bool reload=false;
            inboxBusy=true;if(inbox!=null)inbox.Busy(true);
            try{
                string op="notifications"+(before>0?"?before="+before:"");
                var value=await Task.Run(()=>CollabApi.Call<NoticePage>(account,op,data,cursor));
                if(gen!=inboxGeneration||exiting)return;
                if(compact&&value==null){reload=inbox!=null;return;}
                if(value.items==null)value.items=new Notice[0];
                if(before==0){
                    var old=notices;notices=value.Summary();
                    if(old!=null&&inbox==null&&!editing&&value.items.Length>0){
                        var top=value.items[0];
                        if(top.kind!=1&&top.id>value.seen&&(old.items.Length==0||top.id>old.items[0].id))Note(top.title,top.detail);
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
