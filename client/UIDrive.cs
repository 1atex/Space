using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SpaceDrive {
    // All controls in this popover are owned by the window. Closing it releases
    // the activity rows and drawing resources without stopping the drive.
    internal sealed partial class DrivePanel:Form {
        internal readonly Button Explorer,Invite,Options,Transfers,OfflineButton,CreateFolder,Alerts,Search;
        internal readonly LinkLabel UpdateLink;
        readonly Label heading,identity,quota,percent,state,rate,notice;
        readonly ActionButton online;
        readonly UsageBar capacity,progress;
        readonly Label blank;
        readonly ActivityRow[] rows;
        readonly ToolTip hints=new ToolTip();
        readonly Profile profile;
        string[] names=new string[0];
        readonly ContextMenuStrip people=Artwork.Menu();
        readonly List<Font> fonts=new List<Font>();
        internal bool CanDismiss {get{return !people.Visible;}}
        static readonly Color green=Surface.success;
        const int W=398,H=549;
        static readonly Color bg=Surface.surface, ink=Surface.ink, muted=Surface.muted;
        Font Face(float size,bool strong=false){
            var f=new Font(strong?"Segoe UI Semibold":"Segoe UI",size,GraphicsUnit.Point);
            fonts.Add(f);return f;
        }
        Label Caption(string text,int x,int y,int w,int h,float size,Color color,bool bold=false,bool right=false){
            var label=new Label{Bounds=new Rectangle(x,y,w,h),ForeColor=color,Text=text,UseMnemonic=false,
                Font=Face(size,bold),AutoEllipsis=true,TextAlign=right?ContentAlignment.MiddleRight:ContentAlignment.MiddleLeft};
            Controls.Add(label);return label;
        }
        ActionButton Action(string name,string icon,int x,int y,int w,int h,bool primary=false,bool subtle=false){
            var button=new ActionButton{Bounds=new Rectangle(x,y,w,h),Text=name,AccessibleName=name,Glyph=icon,Subtle=subtle,
                Font=Face(10,primary),BackColor=primary?Surface.primaryFill:Surface.secondary,ForeColor=primary?Surface.onPrimary:ink};
            Controls.Add(button);return button;
        }
        ActionButton Symbol(string name,string icon,int x){
            var b=Action("",icon,x,19,32,32,false,true);
            b.AccessibleName=name;hints.SetToolTip(b,name);return b;
        }
        UsageBar Bar(int y,int h){
            var bar=new UsageBar{Bounds=new Rectangle(32,y,W-64,h),BackColor=Surface.card};
            Controls.Add(bar);return bar;
        }
        internal DrivePanel(Profile p){
            profile=p;Text="Space";BackColor=bg;ForeColor=ink;DoubleBuffered=true;
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            Font=Face(10);KeyPreview=true;
            ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;
            FormBorderStyle=FormBorderStyle.None;ClientSize=new Size(W,H);
            heading=Caption("Space",67,10,162,28,16,ink,true);
            identity=Caption("",67,36,164,22,9,muted);
            Search=Symbol(Lang.T("Поиск по диску  ·  Ctrl+Shift+F", "Search drive  ·  Ctrl+Shift+F"),"search",236);
            Alerts=Symbol(Lang.T("Центр уведомлений", "Notification center"),"bell",273);
            ((ActionButton)Alerts).Decoration=DrawBadge;
            Options=Symbol(Lang.T("Меню Space", "Space menu"),"settings",310);
            Symbol(Lang.T("Закрыть", "Close"),"close",349).Click+=delegate{Close();};
            quota=Caption("",30,76,275,22,10,ink,true);
            percent=Caption("",305,76,63,22,9.5f,Surface.accent,true,true);
            quota.BackColor=percent.BackColor=Surface.card;
            capacity=Bar(105,6);
            Explorer=Action(Lang.T("Открыть диск", "Open drive"),"folder",16,132,179,40,true);
            Invite=Action(Lang.T("Пригласить", "Invite"),"invite",203,132,179,40);
            CreateFolder=Action(Lang.T("Общая папка", "Shared folder"),"new",16,180,179,36);
            CreateFolder.AccessibleName=Lang.T("Создать общую папку", "Create shared folder");
            hints.SetToolTip(CreateFolder,Lang.T("Создать общую папку", "Create shared folder"));
            OfflineButton=Action(Lang.T("Офлайн и сеть", "Offline and LAN"),"offline",203,180,179,36);

            Transfers=Action(Lang.T("Передачи", "Transfers"),"updown",25,231,104,25);
            Transfers.BackColor=Surface.card;
            Transfers.ForeColor=Surface.accent;
            rate=Caption("",132,231,210,25,9,muted,false,true);
            state=Caption("",30,256,312,21,9,ink);
            progress=Bar(282,4);
            foreach(var item in new Control[]{state,rate,progress}){
                item.BackColor=Surface.card;
                item.Cursor=Cursors.Hand;
                item.Click+=delegate{Transfers.PerformClick();};
            }
            var arrow=Action("","next",345,242,28,33);
            arrow.BackColor=Surface.card;arrow.ForeColor=Surface.accent;
            arrow.AccessibleName=Transfers.Text;
            arrow.Click+=delegate{Transfers.PerformClick();};
            var history=Action(Lang.T("Активность  ›", "Activity  ›"),null,14,303,125,30,false,true);
            history.Font=Face(11,true);history.Click+=delegate{ShowRecent();};
            hints.SetToolTip(history,Lang.T("Все недавние события и поиск", "Recent activity and search"));
            online=Action("",null,249,304,129,28);
            online.BackColor=Surface.surface;
            online.ForeColor=green;
            online.Click+=delegate{ShowOnline();};
            blank=Caption(Lang.T("Здесь появятся события ваших папок", "Folder activity will appear here"),18,352,360,78,10,muted);
            blank.TextAlign=ContentAlignment.MiddleCenter;
            rows=new ActivityRow[3];
            var title=Face(9.5f,true);var detail=Face(9);
            for(int i=0;i<rows.Length;i++){
                var row=new ActivityRow(title,detail){Visible=false,Bounds=new Rectangle(20,339+i*49,358,48)};
                rows[i]=row;Controls.Add(row);
                Wire(row);
            }
            notice=Caption("Space "+Installation.Version,18,506,104,28,9,muted);
            UpdateLink=new LinkLabel{Bounds=new Rectangle(121,506,258,28),LinkColor=Surface.accent,DisabledLinkColor=muted,
                ActiveLinkColor=ink,TextAlign=ContentAlignment.MiddleRight,Font=Face(9),AutoEllipsis=true,
                LinkBehavior=LinkBehavior.HoverUnderline};
            Controls.Add(UpdateLink);
            Backdrop.Attach(this);
            KeyDown+=delegate(object sender,KeyEventArgs e){
                if(e.Control&&e.KeyCode==Keys.F){e.SuppressKeyPress=true;if(e.Shift){if(recent!=null&&recent.Visible)HideRecent();Search.PerformClick();}else ShowRecent();return;}
                if(e.KeyCode!=Keys.Escape)return;
                e.SuppressKeyPress=true;
                if(recent!=null&&recent.Visible)HideRecent();else Close();
            };
        }
        internal void Place(){
            var area=Screen.FromPoint(Cursor.Position).WorkingArea;
            Location=new Point(Math.Max(area.Left,area.Right-Width-10),Math.Max(area.Top,area.Bottom-Height-10));
        }
        protected override void OnLoad(EventArgs e){
            base.OnLoad(e);
            var work=Screen.FromPoint(Cursor.Position).WorkingArea;
            if(Height>work.Height-12 || Width>work.Width-12){
                AutoScroll=true;
                ClientSize=new Size(Math.Min(work.Width-10,Width+SystemInformation.VerticalScrollBarWidth+2),Math.Min(work.Height-10,Height));
            }
            Place();
        }
        protected override void OnPaint(PaintEventArgs e){
            base.OnPaint(e);
            var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            var old=g.Save();
            g.TranslateTransform(AutoScrollPosition.X,AutoScrollPosition.Y);
            float scale=(heading.Left-AutoScrollPosition.X)/67f;
            g.ScaleTransform(scale,scale);
            using(var line=new Pen(Surface.divider))g.DrawLine(line,19,497,W-19,497);
            Brand.Draw(g,new RectangleF(19,15,39,39));
            Artwork.Fill(g,Surface.card,16,66,366,57,8);
            Artwork.Fill(g,Surface.card,16,226,366,69,8);
            g.Restore(old);
            using(var line=new Pen(Surface.divider))g.DrawRectangle(line,0,0,ClientSize.Width-1,ClientSize.Height-1);
        }
        void ShowOnline(){
            people.Items.Clear();
            if(names.Length==0)people.Items.Add(Lang.T("Сейчас никого нет", "Nobody online")).Enabled=false;
            foreach(string who in names)people.Items.Add(who.Replace("&","&&"));
            people.Show(online,new Point(0,online.Height));
        }
        static string Quantity(long value){return (value/1073741824.0).ToString("0.##")+Lang.T(" ГиБ", " GiB");}
        internal void Render(bool connected,bool starting,bool disconnected,long used,string status,int done,
                bool warning,string download,ActivityEntry[] events,string[] current,WorkspaceView view,string update){
            heading.Text=connected?"Space ("+profile.drive+":)" : "Space";
            identity.Text=connected?(disconnected?Lang.T("Без сети · только чтение", "Offline · read-only"):Lang.T("Подключено  ·  ", "Connected  ·  ")+profile.username):
                starting?Lang.T("Подключение…", "Connecting…"):Lang.T("Нет подключения", "Disconnected");
            identity.ForeColor=!connected||disconnected?Surface.accent:green;
            if(hints.GetToolTip(identity)==String.Empty)hints.SetToolTip(identity,profile.username+"  ·  "+profile.server);
            double fill=profile.capacityBytes>0?Math.Min(1,Math.Max(0,used/(double)profile.capacityBytes)):0;
            quota.Text=connected?Quantity(used)+Lang.T(" из ", " of ")+Quantity(profile.capacityBytes):Lang.T("Проверяем доступное место…", "Checking free space…");
            capacity.Value=fill;
            percent.Text=connected?fill.ToString("0%"):"";
            mounted=connected;readonlyMode=disconnected;
            SetActions();
            string upload="";
            int split=status.LastIndexOf(" · ",StringComparison.Ordinal);
            if(split>=0&&status.EndsWith(Lang.T("Б/с", "B/s"),StringComparison.Ordinal)){
                upload=status.Substring(split+3);
                status=status.Substring(0,split);
            }
            rate.Text=disconnected||!connected?"":(upload.Length==0?"":"↑ "+upload+"      ")+
                (String.IsNullOrEmpty(download)?"":"↓ "+download);
            state.Text=disconnected?Lang.T("Доступны сохранённые копии для чтения", "Saved copies available read-only"):status==Lang.T("Подключено", "Connected")?Lang.T("Все файлы отправлены", "All files uploaded"):status;
            state.ForeColor=warning?Surface.error:muted;
            hasProgress=done>=0&&!disconnected;progress.Value=Math.Min(1,Math.Max(0,done/100.0));
            names=connected&&!disconnected&&current!=null?current:new string[0];
            online.Text=connected&&!disconnected?Lang.T("●  В сети   ", "●  Online   ")+names.Length+"  ›":"";
            var items=events??new ActivityEntry[0];
            UpdateRecent(connected&&!disconnected?items:null,view);
            int count=connected&&!disconnected?Math.Min(rows.Length,items.Length):0;
            for(int i=0;i<rows.Length;i++){
                if(i<count)rows[i].Bind(items[i],view,hints);
            }
            ShowOverview();
            blank.Text=disconnected?Lang.T("События обновятся при подключении", "Activity will refresh when connected"):Lang.T("Здесь появятся события ваших папок", "Folder activity will appear here");
            UpdateLink.Text=update;
        }
        protected override void Dispose(bool disposing){
            if(disposing){hints.Dispose();people.Dispose();}
            base.Dispose(disposing);
            if(disposing){foreach(var f in fonts)f.Dispose();fonts.Clear();}
        }
    }

    internal sealed class UsageBar:Control {
        double value;
        internal double Value{set{if(this.value==value)return;this.value=value;Invalidate();}}
        internal UsageBar(){DoubleBuffered=true;}
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            Artwork.Fill(g,Surface.divider,0,0,Width,Height,Height/2f);
            Artwork.Fill(g,value>.95&&Height>4?Surface.error:Surface.primaryFill,0,0,(float)(Width*value),Height,Height/2f);
        }
    }

    internal sealed class ActivityRow:Control {
        readonly Font title,small;
        static readonly Color[] Colors={Surface.success,Surface.accent,Color.FromArgb(204,186,255),Color.FromArgb(255,195,150)};
        string who="",action="",path="",ago="";
        internal ActivityEntry Entry {get;private set;}
        bool hover;
        internal ActivityRow(Font headline,Font sub){
            title=headline;small=sub;DoubleBuffered=true;Cursor=Cursors.Hand;
            TabStop=true;AccessibleRole=AccessibleRole.PushButton;
        }
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hover=true;Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hover=false;Invalidate();}
        protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
        protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
        protected override bool ProcessDialogKey(Keys key){
            if(key==Keys.Enter||key==Keys.Space){OnClick(EventArgs.Empty);return true;}
            return base.ProcessDialogKey(key);
        }
        static string Since(DateTime utc){
            var span=DateTime.UtcNow-utc;
            if(span.TotalMinutes<1)return Lang.T("сейчас", "now");
            if(span.TotalHours<1)return (int)span.TotalMinutes+Lang.T(" мин", " min");
            if(span.TotalDays<1)return (int)span.TotalHours+Lang.T(" ч", " h");
            return utc.ToLocalTime().ToString("dd.MM");
        }
        internal void Bind(ActivityEntry entry,WorkspaceView view,ToolTip hint){
            Entry=entry;
            string file=entry.DisplayPath(view);
            string label=entry.Text??"";
            string user=entry.User??"";
            string time=entry.Action=="edit"?Lang.T("сейчас", "now"):entry.Sending?(entry.Total>0?Math.Min(1,(double)entry.Done/entry.Total).ToString("0%"):Lang.T("идёт", "active")):Since(entry.Utc);
            if(user==who&&label==action&&path==file&&time==ago)return;
            who=user;action=label;path=file;ago=time;
            AccessibleName=who+" "+action+" "+file+" "+time;
            hint.SetToolTip(this,AccessibleName+"\n"+(entry.Sending||entry.Action=="delete"?Lang.T("Открыть папку", "Open folder"):Lang.T("Показать в Проводнике", "Show in Explorer")));
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e){
            float s=Width/358f;
            var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            if(hover||Focused)Artwork.Fill(g,Surface.secondary,0,0,Width,Height,5*s);
            Color color=Colors[(who.Length==0?0:who[0])%Colors.Length];
            Artwork.Fill(g,Color.FromArgb(38,color),1,7*s,33*s,33*s,16.5f*s);
            const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g,who.Length==0?"S":who.Substring(0,1).ToUpperInvariant(),title,new Rectangle(1,(int)(7*s),(int)(33*s),(int)(33*s)),color,flags|TextFormatFlags.HorizontalCenter);
            var top=new Rectangle((int)(45*s),path.Length==0?0:(int)(2*s),(int)(244*s),path.Length==0?Height:(int)(23*s));
            TextRenderer.DrawText(g,(who+"  "+action).Trim(),title,top,Surface.ink,flags);
            TextRenderer.DrawText(g,path,small,new Rectangle((int)(45*s),(int)(23*s),(int)(312*s),(int)(21*s)),Surface.muted,flags|TextFormatFlags.PathEllipsis);
            TextRenderer.DrawText(g,ago,small,new Rectangle((int)(290*s),(int)(2*s),(int)(65*s),(int)(23*s)),Surface.muted,flags|TextFormatFlags.Right);
        }
    }
}
