using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive {
    internal sealed partial class DrivePanel {
        internal event Action<ActivityEntry> Locate;
        static readonly ActivityEntry[] Empty=new ActivityEntry[0];
        ActivityEntry[] source=Empty,filtered=Empty;
        WorkspaceView projection;
        Panel recent;
        TextBox find;
        Label range,noMatch;
        ActionButton prev,next,others;
        ActivityRow[] results;
        bool skipSelf;
        bool mounted,readonlyMode;
        int offset;
        const int Page=7;

        void Wire(ActivityRow row){
            row.Click+=delegate{
                var select=Locate;
                if(select!=null&&row.Entry!=null)select(row.Entry);
            };
        }
        void UpdateRecent(ActivityEntry[] events,WorkspaceView view){
            var input=events??Empty;
            bool changed=input!=source||view!=projection;
            source=input;projection=view;
            if(recent==null||!recent.Visible)return;
            if(changed)Filter(false);else PaintResults();
        }
        void Filter(bool reset){
            if(reset)offset=0;
            string q=find.Text.Trim();
            filtered=source.Where(x=>(!skipSelf||!String.Equals(x.User,profile.username,StringComparison.OrdinalIgnoreCase))
                && x.Matches(q,projection)).ToArray();
            if(offset>=filtered.Length)offset=Math.Max(0,filtered.Length-1)/Page*Page;
            PaintResults();
        }
        void PaintResults(){
            int end=Math.Min(offset+Page,filtered.Length);
            for(int i=0;i<results.Length;i++){
                var row=results[i];
                if(offset+i<end)row.Bind(filtered[offset+i],projection,hints);
                row.Visible=offset+i<end;
            }
            noMatch.Visible=end==0;
            noMatch.Text=source.Length==0?Lang.T("Пока нет событий", "No activity yet"):Lang.T("Ничего не найдено", "No matches");
            range.Text=end==0?"":(offset+1)+"–"+end+Lang.T(" из ", " of ")+filtered.Length;
            prev.Enabled=offset>0;next.Enabled=end<filtered.Length;
        }
        void HideRecent(){
            if(recent==null||!recent.Visible)return;
            recent.Hide();
            foreach(Control c in Controls)if(c!=recent&&c!=UpdateLink&&c!=online&&!(c is ActivityRow))c.Show();
            ShowOverview();
            SetActions();
            Explorer.Focus();
        }
        void ShowOverview(){
            if(recent!=null&&recent.Visible)return;
            int extra=queue.Expanded?26:0;
            float s=PanelScale;
            int count=Math.Min(rows.Length,source.Length);
            int y=AutoScrollPosition.Y;
            queue.Height=(int)Math.Round((44+extra)*s);
            history.Top=y+(int)Math.Round((334+extra)*s);
            online.Top=y+(int)Math.Round((339+extra)*s);
            online.Visible=mounted&&!readonlyMode;
            for(int i=0;i<rows.Length;i++){
                rows[i].Top=y+(int)Math.Round((377+extra+i*RowHeight)*s);
                rows[i].Visible=i<count;
            }
            int footer=Body+extra+count*RowHeight;
            UpdateLink.Top=y+(int)Math.Round((footer-5)*s);
            UpdateLink.Visible=showUpdate;
            ResizePanel(footer+(showUpdate?35:0));
        }
        void SetActions(){
            bool home=recent==null||!recent.Visible;
            OpenApp.Enabled=home&&!readonlyMode;
            bool usable=mounted&&home;
            Explorer.Enabled=Transfers.Enabled=OfflineButton.Enabled=usable;
            Alerts.Enabled=usable;
            Search.Enabled=Invite.Enabled=CreateFolder.Enabled=usable&&!readonlyMode;
        }
        internal void ShowRecent(){
            if(recent==null)BuildRecent();
            foreach(Control c in Controls)if(c!=recent)c.Hide();
            ResizePanel(H);
            recent.Show();recent.BringToFront();
            Filter(true);find.Focus();find.SelectAll();
        }
        void BuildRecent(){
            recent=new Panel{BackColor=bg,Size=new Size(W-2,H-2),Visible=false};
            recent.SuspendLayout();
            var text=Face(9.5f,true);
            var fine=Face(9);
            Func<string,int,int,int,ActionButton> btn=(label,x,y,w)=>{
                var b=new ActionButton{Bounds=new Rectangle(x,y,w,32),BackColor=Surface.secondary,ForeColor=ink,
                    Font=text,Text=label,AccessibleName=label};
                recent.Controls.Add(b);return b;
            };
            var back=btn(Lang.T("‹  Назад", "‹  Back"),12,12,83);
            back.Subtle=true;back.ForeColor=Surface.accent;
            back.Click+=delegate{HideRecent();};
            recent.Controls.Add(new Label{Text=Lang.T("Активность", "Activity"),ForeColor=ink,Font=Face(13,true),
                TextAlign=ContentAlignment.MiddleCenter,Bounds=new Rectangle(110,9,175,38)});
            var close=btn("",346,12,34);close.Subtle=true;close.Glyph="close";close.AccessibleName=Lang.T("Закрыть", "Close");
            close.Click+=delegate{Close();};
            recent.Controls.Add(new Label{Text=Lang.T("Файл, папка или участник", "File, folder or member"),ForeColor=muted,Font=fine,
                Bounds=new Rectangle(17,54,300,19)});
            var box=new Panel{BackColor=bg,Bounds=new Rectangle(19,77,221,33)};
            box.Paint+=delegate(object sender,PaintEventArgs e){
                var g=e.Graphics;var s=box.Width/221f;
                g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Artwork.Field(g,new RectangleF(.5f,.5f,box.Width-2,box.Height-2),s,find.BackColor,find.Focused);
                using(var pen=new Pen(find.Focused?Surface.accent:muted,1.5f*s)){
                    g.DrawEllipse(pen,10*s,9*s,11*s,11*s);
                    g.DrawLine(pen,19.5f*s,18.5f*s,24*s,23*s);
                }
            };
            find=new TextBox{AccessibleName=Lang.T("Поиск по активности", "Search activity"),MaxLength=255,Font=Face(10),BackColor=Surface.secondary,
                ForeColor=ink,BorderStyle=BorderStyle.None,Bounds=new Rectangle(33,7,180,20)};
            box.Click+=delegate{find.Focus();};
            find.Enter+=delegate{find.BackColor=Surface.card;box.Invalidate();};
            find.Leave+=delegate{find.BackColor=Surface.secondary;box.Invalidate();};
            find.KeyDown+=delegate(object sender,KeyEventArgs e){
                if(e.KeyCode==Keys.Enter&&filtered.Length>offset){
                    e.SuppressKeyPress=true;
                    if(Locate!=null)Locate(filtered[offset]);
                }
            };
            find.TextChanged+=delegate{Filter(true);};
            box.Controls.Add(find);recent.Controls.Add(box);
            others=btn(Lang.T("Только другие", "Others only"),248,77,129);
            others.Click+=delegate{
                skipSelf=!skipSelf;
                others.Text=skipSelf?Lang.T("✓  Без меня", "✓  Exclude me"):Lang.T("Только другие", "Others only");
                others.BackColor=skipSelf?Surface.primaryFill:Surface.secondary;
                Filter(true);
            };
            results=new ActivityRow[Page];
            for(int i=0;i<Page;i++){
                var row=results[i]=new ActivityRow(text,fine){Bounds=new Rectangle(19,125+i*52,358,49)};
                Wire(row);recent.Controls.Add(row);
            }
            noMatch=new Label{Bounds=new Rectangle(20,245,355,56),Font=text,TextAlign=ContentAlignment.MiddleCenter,
                ForeColor=muted,Visible=false};
            recent.Controls.Add(noMatch);
            range=new Label{Bounds=new Rectangle(17,498,159,32),ForeColor=muted,Font=fine,TextAlign=ContentAlignment.MiddleLeft};
            recent.Controls.Add(range);
            prev=btn(Lang.T("‹  Новее", "‹  Newer"),188,498,91);
            next=btn(Lang.T("Старее  ›", "Older  ›"),286,498,91);
            prev.Click+=delegate{offset=Math.Max(0,offset-Page);PaintResults();};
            next.Click+=delegate{if(offset+Page<filtered.Length)offset+=Page;PaintResults();};
            recent.ResumeLayout();
            float scale=PanelScale;
            if(scale!=1f)recent.Scale(new SizeF(scale,scale));
            AutoScrollPosition=Point.Empty;
            recent.Location=new Point(1,1);
            Controls.Add(recent);
        }
    }
}
