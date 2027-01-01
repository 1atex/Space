using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class DrivePanel:Form {
        internal readonly Button Explorer,ManageFolders,Invite,Options,Transfers,OfflineButton,CreateFolder,Alerts,Search;
        internal readonly LinkLabel UpdateLink;
        readonly Label heading,identity,drive,quota,percent;
        readonly ActionButton online;
        readonly DriveCommand queue,history;
        readonly UsageBar capacity;
        readonly ActivityRow[] rows;
        readonly ToolTip hints=new ToolTip();
        readonly Profile profile;
        string[] names=new string[0];
        readonly ContextMenuStrip people=Artwork.Menu();
        readonly List<Font> fonts=new List<Font>();
        internal bool CanDismiss {get{return !people.Visible;}}
        const int W=398,H=549,Body=386,RowHeight=50;
        static readonly Color bg=Surface.surface,ink=Surface.ink,muted=Surface.muted;
        bool showUpdate,loaded;
        int desiredHeight=Body;
        Rectangle work;
        float PanelScale {get{return (heading.Left-AutoScrollPosition.X)/64f;}}
        Font Face(float size,bool strong=false){
            var f=new Font(strong?"Segoe UI Semibold":"Segoe UI",size,GraphicsUnit.Point);
            fonts.Add(f);return f;
        }
        Label Caption(string text,int x,int y,int w,int h,float size,Color color,bool bold=false,bool right=false){
            var label=new Label{Bounds=new Rectangle(x,y,w,h),ForeColor=color,Text=text,UseMnemonic=false,
                Font=Face(size,bold),AutoEllipsis=true,TextAlign=right?ContentAlignment.MiddleRight:ContentAlignment.MiddleLeft};
            Controls.Add(label);return label;
        }
        ActionButton Symbol(string name,string icon,int x){
            var b=new ActionButton{Bounds=new Rectangle(x,17,34,34),Glyph=icon,Subtle=true,
                ForeColor=ink,AccessibleName=name};
            Controls.Add(b);hints.SetToolTip(b,name);return b;
        }
        DriveCommand Command(string name,string icon,int x,int y,int w,int h,bool compact){
            var b=new DriveCommand{Bounds=new Rectangle(x,y,w,h),Text=name,AccessibleName=name,IconName=icon,
                Compact=compact,Font=Face(compact?9.5f:10.5f,!compact),ForeColor=ink};
            Controls.Add(b);return b;
        }
        internal DrivePanel(Profile p){
            profile=p;Text="Veldisk";BackColor=bg;ForeColor=ink;DoubleBuffered=true;
            AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;
            Font=Face(10);KeyPreview=true;
            ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;
            FormBorderStyle=FormBorderStyle.None;ClientSize=new Size(W,Body);
            heading=Caption("Veldisk",64,9,156,26,15,ink,true);
            identity=Caption("",76,34,149,21,9,muted);
            hints.SetToolTip(identity,p.username+"  ·  "+p.server);
            Search=Symbol(Lang.T("Поиск по диску  ·  Ctrl+Shift+F","Search drive  ·  Ctrl+Shift+F"),"search",232);
            Alerts=Symbol(Lang.T("Центр уведомлений","Notification center"),"bell",271);
            ((ActionButton)Alerts).Decoration=DrawBadge;
            Options=Symbol(Lang.T("Меню Veldisk","Veldisk menu"),"settings",310);
            Symbol(Lang.T("Закрыть","Close"),"close",349).Click+=delegate{Close();};

            drive=Caption("",99,76,139,26,13,ink,true);
            quota=Caption("",100,105,259,22,9.5f,muted);
            percent=Caption("",239,78,126,23,10,Surface.accent,true,true);
            drive.BackColor=quota.BackColor=percent.BackColor=Surface.card;
            capacity=new UsageBar{Bounds=new Rectangle(102,134,262,5),BackColor=Surface.card};
            Controls.Add(capacity);
            Explorer=new ActionButton{Bounds=new Rectangle(31,157,146,37),Text=Lang.T("Открыть диск","Open drive"),
                Glyph="folder",Font=Face(10.5f,true),ForeColor=Surface.onPrimary,BackColor=Surface.primaryFill};
            Controls.Add(Explorer);
            ManageFolders=new ActionButton{Bounds=new Rectangle(185,157,182,37),Text=Lang.T("Управление папками","Manage folders"),
                Glyph="browser",Font=Face(10),ForeColor=ink,BackColor=Surface.secondary};
            hints.SetToolTip(ManageFolders,Lang.T("Открыть управление папками в браузере","Manage folders in your browser"));
            Controls.Add(ManageFolders);
            Invite=Command(Lang.T("Пригласить","Invite"),"invite",16,219,120,59,true);
            CreateFolder=Command(Lang.T("Создать папку","New folder"),"new",139,219,120,59,true);
            CreateFolder.AccessibleName=Lang.T("Создать общую папку","Create shared folder");
            hints.SetToolTip(CreateFolder,CreateFolder.AccessibleName);
            OfflineButton=Command(Lang.T("Офлайн и сеть","Offline and LAN"),"offline",262,219,120,59,true);
            queue=Command(Lang.T("Передачи","Transfers"),"updown",16,289,366,44,false);
            queue.Small=Face(9.5f);
            Transfers=queue;
            history=Command(Lang.T("Активность","Activity"),"history",16,334,220,43,false);
            history.Click+=delegate{ShowRecent();};
            hints.SetToolTip(history,Lang.T("Все недавние события и поиск","Recent activity and search"));
            online=new ActionButton{Bounds=new Rectangle(244,339,139,33),Subtle=true,
                ForeColor=Surface.accent,Glyph="people",Font=Face(9.5f)};
            online.Click+=delegate{ShowOnline();};
            Controls.Add(online);
            rows=new ActivityRow[3];
            var title=Face(10,true);var detail=Face(9.5f);
            for(int i=0;i<rows.Length;i++){
                var row=new ActivityRow(title,detail){Visible=false,Bounds=new Rectangle(20,377+i*RowHeight,358,49)};
                rows[i]=row;Controls.Add(row);Wire(row);
            }
            UpdateLink=new LinkLabel{Bounds=new Rectangle(18,Body,362,31),LinkColor=Surface.accent,
                DisabledLinkColor=muted,ActiveLinkColor=ink,TextAlign=ContentAlignment.MiddleCenter,
                Visible=false,Font=Face(9.5f),AutoEllipsis=true,LinkBehavior=LinkBehavior.HoverUnderline};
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
            work=Screen.FromPoint(Cursor.Position).WorkingArea;
            FitPanel();
        }
        protected override void OnLoad(EventArgs e){
            base.OnLoad(e);
            loaded=true;
            Place();
        }
        void ResizePanel(int height){
            if(desiredHeight==height)return;
            desiredHeight=height;
            if(loaded)FitPanel();
        }
        static Rectangle CenteredBounds(Rectangle area,int width,int height){
            width=Math.Min(width,area.Width-20);
            height=Math.Min(height,area.Height-20);
            return new Rectangle(area.Left+(area.Width-width)/2,area.Top+(area.Height-height)/2,width,height);
        }
        void FitPanel(){
            float scale=PanelScale;
            int width=(int)Math.Round(W*scale),height=(int)Math.Round(desiredHeight*scale);
            bool scroll=height>work.Height-20||width>work.Width-20;
            if(scroll)width+=SystemInformation.VerticalScrollBarWidth;
            SuspendLayout();
            AutoScrollPosition=Point.Empty;
            AutoScroll=scroll;
            Bounds=CenteredBounds(work,width,height);
            ResumeLayout();
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e){
            base.OnPaint(e);
            var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            var old=g.Save();
            g.TranslateTransform(AutoScrollPosition.X,AutoScrollPosition.Y);
            g.ScaleTransform(PanelScale,PanelScale);
            Brand.Draw(g,new RectangleF(16,14,40,40));
            Artwork.Fill(g,!mounted||readonlyMode?Surface.accent:Surface.success,67,42,7,7,3.5f);
            Artwork.Fill(g,Surface.card,16,65,366,144,9);
            using(var border=new Pen(Surface.divider)){
                using(var path=Artwork.Rounded(new RectangleF(16,65,366,144),9))g.DrawPath(border,path);
                g.DrawLine(border,137,231,137,267);
                g.DrawLine(border,260,231,260,267);
                g.DrawLine(border,20,284,W-20,284);
            }
            DrawDisk(g);
            g.Restore(old);
            using(var line=new Pen(Surface.divider))g.DrawRectangle(line,0,0,ClientSize.Width-1,ClientSize.Height-1);
        }
        void DrawDisk(Graphics g){
            var old=g.Save();
            g.TranslateTransform(31,83);
            using(var top=new GraphicsPath()){
                top.AddBezier(8,9,9,5,11,4,15,4);
                top.AddLine(15,4,45,4);
                top.AddBezier(45,4,49,4,51,5,52,9);
                top.AddLine(52,9,60,37);
                top.AddLine(60,37,0,37);
                top.CloseFigure();
                using(var b=new LinearGradientBrush(new Point(14,4),new Point(22,39),Color.FromArgb(207,227,247),Color.FromArgb(110,143,180)))
                    g.FillPath(b,top);
            }
            Artwork.Fill(g,Color.FromArgb(75,90,110),0,29,60,20,5);
            Artwork.Fill(g,Color.FromArgb(228,237,248),0,29,60,17,5);
            Artwork.Fill(g,Color.FromArgb(42,59,80),6,35,48,5,2.5f);
            Artwork.Fill(g,mounted&&!readonlyMode?Color.FromArgb(81,226,180):Surface.disabled,46,36,5,3,1.5f);
            g.TranslateTransform(18,6);g.ScaleTransform(1,.87f);
            Brand.Draw(g,new RectangleF(0,0,24,24));
            g.Restore(old);
        }
        void ShowOnline(){
            people.Items.Clear();
            if(names.Length==0)people.Items.Add(Lang.T("Сейчас никого нет", "Nobody online")).Enabled=false;
            foreach(string who in names)people.Items.Add(who.Replace("&","&&"));
            people.Show(online,new Point(0,online.Height));
        }
        static string Quantity(long value){
            if(value>0&&value<(1L<<30))return VersionInfo.Bytes(value);
            return (value/1073741824.0).ToString("0.##")+Lang.T(" ГиБ"," GiB");
        }
        internal void Render(bool connected,bool starting,bool disconnected,long used,string status,int done,
                bool warning,string download,ActivityEntry[] events,string[] current,WorkspaceView view,string update){
            if(mounted!=connected||readonlyMode!=disconnected)Invalidate();
            mounted=connected;readonlyMode=disconnected;
            identity.Text=connected?(disconnected?Lang.T("Без сети · только чтение","Offline · read-only"):
                Lang.T("Подключено · ","Connected · ")+profile.username):
                starting?Lang.T("Подключение…","Connecting…"):Lang.T("Нет подключения","Disconnected");
            drive.Text=Lang.T("Диск ","Drive ")+profile.drive+":";
            long total=profile.capacityBytes;
            bool known=connected&&total>0;
            double fill=known?Math.Min(1,Math.Max(0,used/(double)total)):0;
            quota.Text=!connected?Lang.T("Проверяем доступное место…","Checking free space…"):
                !known?Quantity(used)+Lang.T(" занято"," used"):
                String.Format(Lang.T("Свободно {0} из {1}","{0} free of {1}"),Quantity(Math.Max(0,total-used)),Quantity(total));
            capacity.Value=fill;
            percent.Text=known?String.Format(Lang.T("Занято {0:0%}","{0:0%} used"),fill):"";
            percent.ForeColor=fill>.95?Surface.error:Surface.accent;
            SetActions();
            string upload="";
            int split=status.LastIndexOf(" · ",StringComparison.Ordinal);
            if(split>=0&&status.EndsWith(Lang.T("Б/с","B/s"),StringComparison.Ordinal)){
                upload=status.Substring(split+3);
                status=status.Substring(0,split);
            }
            var speed=disconnected||!connected?"":(upload.Length==0?"":"↑ "+upload)+
                (String.IsNullOrEmpty(download)?"":(upload.Length==0?"":"    ")+"↓ "+download);
            bool idle=connected&&!disconnected&&!warning&&done<0&&(status==Lang.T("Подключено","Connected")||status.Length==0);
            string info=disconnected?Lang.T("Без сети · только чтение","Offline · read-only"):
                idle?(speed.Length==0?Lang.T("Очередь пуста","Queue empty"):speed):status;
            bool expanded=warning||(!disconnected&&done>=0)||info.Length>25||(!idle&&speed.Length!=0);
            queue.Status(info,expanded&&!idle?speed:"",disconnected?-1:done,warning,expanded);
            if(hints.GetToolTip(queue)!=info)hints.SetToolTip(queue,info);
            names=connected&&!disconnected&&current!=null?current:new string[0];
            online.Text=Lang.T("В сети · ","Online · ")+names.Length;
            online.AccessibleName=online.Text;
            var items=connected&&!disconnected?events??Empty:Empty;
            UpdateRecent(items,view);
            for(int i=0;i<Math.Min(rows.Length,items.Length);i++)rows[i].Bind(items[i],view,hints);
            showUpdate=!String.IsNullOrWhiteSpace(update);
            UpdateLink.Text=update;
            ShowOverview();
        }
        protected override void Dispose(bool disposing){
            if(disposing){hints.Dispose();people.Dispose();}
            base.Dispose(disposing);
            if(disposing){foreach(var f in fonts)f.Dispose();fonts.Clear();}
        }
    }

    internal sealed class DriveCommand:Button {
        internal string IconName;
        internal bool Compact;
        internal Font Small;
        internal bool Expanded {get;private set;}
        bool hover,warning;
        int progress=-1;
        string info="",rate="";
        internal DriveCommand(){
            FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;
            DoubleBuffered=true;Cursor=Cursors.Hand;UseMnemonic=false;
        }
        internal void Status(string value,string speed,int done,bool error,bool expanded){
            if(value==info&&speed==rate&&progress==done&&warning==error&&Expanded==expanded)return;
            info=value;rate=speed;progress=done;warning=error;Expanded=expanded;
            AccessibleDescription=info+" "+rate;Invalidate();
        }
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hover=true;Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hover=false;Invalidate();}
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;
            float s=g.DpiX/96f;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.Clear(Parent.BackColor);
            if(Enabled&&hover)Artwork.Fill(g,MouseButtons==MouseButtons.Left?Surface.selected:Surface.secondary,0,0,Width,Height,5*s);
            Color text=Enabled?Surface.ink:Surface.disabled;
            Color icon=Enabled?Surface.accent:Surface.disabled;
            const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter;
            if(Compact){
                Artwork.Glyph(g,icon,IconName,Width/2f-10*s,6*s,20*s);
                TextRenderer.DrawText(g,Text,Font,new Rectangle(0,(int)(28*s),Width,(int)(25*s)),text,flags|TextFormatFlags.HorizontalCenter);
            }else{
                float middle=Expanded?20*s:Height/2f;
                Artwork.Glyph(g,warning?Surface.error:text,IconName,10*s,middle-9*s,18*s);
                TextRenderer.DrawText(g,Text,Font,new Rectangle((int)(39*s),(int)(middle-12*s),(int)(105*s),(int)(24*s)),text,flags);
                bool activity=IconName=="history";
                Artwork.Glyph(g,Surface.muted,"next",activity?134*s:Width-24*s,Height/2f-6*s,12*s);
                if(!activity){
                    var rect=new Rectangle((int)(135*s),(int)(middle-12*s),Width-(int)(171*s),(int)(24*s));
                    TextRenderer.DrawText(g,Expanded?rate:info,Small,rect,warning?Surface.error:Surface.muted,flags|TextFormatFlags.Right);
                    if(Expanded){
                        TextRenderer.DrawText(g,info,Small,new Rectangle((int)(39*s),(int)(31*s),Width-(int)(76*s),(int)(23*s)),
                            warning?Surface.error:Surface.muted,flags);
                        if(progress>=0){
                            float span=Width-76*s;
                            Artwork.Fill(g,Surface.divider,39*s,58*s,span,4*s,2*s);
                            Artwork.Fill(g,Surface.primaryFill,39*s,58*s,span*Math.Min(progress,100)/100f,4*s,2*s);
                        }
                    }
                }
            }
            if(Focused&&ShowFocusCues)ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-3,-3),text,Parent.BackColor);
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
