using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace SpaceDrive {
    // All artwork is drawn at the form's current scale, without icon fonts or a web view.
    internal static class Artwork {
        internal static GraphicsPath Rounded(RectangleF r,float radius) {
            var p=new GraphicsPath();
            float d=Math.Min(Math.Min(r.Width,r.Height),radius*2);
            if(d<=1){p.AddRectangle(r);return p;}
            p.AddArc(r.Left,r.Top,d,d,180,90);
            p.AddArc(r.Right-d,r.Top,d,d,270,90);
            p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);
            p.AddArc(r.Left,r.Bottom-d,d,d,90,90);
            p.CloseFigure();
            return p;
        }

        internal static void Fill(Graphics g,Color c,float x,float y,float w,float h,float radius) {
            if(w<=0||h<=0)return;
            using(var path=Rounded(new RectangleF(x,y,w,h),radius))
            using(var b=new SolidBrush(c))g.FillPath(b,path);
        }

        internal static void Row(Graphics g,Rectangle bounds,Color fill) {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            float s=g.DpiX/96f;
            using(var brush=new SolidBrush(Surface.surface))g.FillRectangle(brush,bounds);
            Fill(g,fill,bounds.Left,bounds.Top+s,bounds.Width-1,bounds.Height-2*s,4*s);
            if(fill==Surface.selected)
                Fill(g,Surface.primaryFill,bounds.Left,bounds.Top+(bounds.Height-18*s)/2,3*s,18*s,1.5f*s);
        }

        internal static void Field(Graphics g,RectangleF bounds,float s,Color fill,bool focused){
            using(var path=Rounded(bounds,4*s)){
                using(var brush=new SolidBrush(fill))g.FillPath(brush,path);
                using(var edge=new Pen(Surface.divider))g.DrawPath(edge,path);
            }
            float h=(focused?2:1)*s;
            Fill(g,focused?Surface.primaryFill:Surface.disabled,bounds.X+2*s,bounds.Bottom-h,bounds.Width-4*s,h,s);
        }

        internal static void ButtonFace(Graphics g,RectangleF bounds,float s,Color fill,bool border){
            using(var path=Rounded(bounds,4*s)){
                using(var brush=new SolidBrush(fill))g.FillPath(brush,path);
                if(border)using(var pen=new Pen(Color.FromArgb(22,Color.White)))g.DrawPath(pen,path);
            }
        }

        internal static ContextMenuStrip Menu(){
            return new ContextMenuStrip{Renderer=new MenuRenderer(),BackColor=Surface.card,ForeColor=Surface.ink};
        }

        internal static void Glyph(Graphics g,Color c,string name,float x,float y,float span) {
            var old=g.Save();g.TranslateTransform(x,y);g.ScaleTransform(span/20f,span/20f);
            using(var pen=new Pen(c,1.65f)) {
                pen.StartCap=pen.EndCap=LineCap.Round;pen.LineJoin=LineJoin.Round;
                switch(name) {
                    case "back":
                        g.DrawLine(pen,3,10,17,10);
                        g.DrawLines(pen,new[]{new Point(9,4),new Point(3,10),new Point(9,16)});break;
                    case "power":
                        g.DrawArc(pen,3,3,14,14,-53,286);g.DrawLine(pen,10,1,10,9);break;
                    case "refresh":
                        g.DrawArc(pen,3,3,14,14,-91,321);
                        g.DrawLines(pen,new[]{new Point(10,6),new Point(16,6),new Point(16,1)});break;
                    case "pause":
                        g.DrawLine(pen,7,3,7,17);g.DrawLine(pen,13,3,13,17);break;
                    case "trash":
                        g.DrawLine(pen,2,5,18,5);g.DrawLine(pen,7,2,13,2);
                        g.DrawLines(pen,new[]{new Point(4,5),new Point(5,18),new Point(15,18),new Point(16,5)});
                        g.DrawLine(pen,8,9,8,14);g.DrawLine(pen,12,9,12,14);break;
                    case "star":
                        g.DrawPolygon(pen,new[]{new Point(10,1),new Point(13,7),new Point(19,8),new Point(14,12),new Point(16,18),
                            new Point(10,15),new Point(4,18),new Point(6,12),new Point(1,8),new Point(7,7)});break;
                    case "send":
                        g.DrawPolygon(pen,new[]{new Point(2,2),new Point(18,10),new Point(2,18),new Point(5,10)});
                        g.DrawLine(pen,5,10,12,10);break;
                    case "delivery":
                        g.DrawRectangle(pen,2,6,16,11);g.DrawLine(pen,2,6,5,2);g.DrawLine(pen,5,2,15,2);
                        g.DrawLine(pen,15,2,18,6);g.DrawLine(pen,10,2,10,10);break;
                    case "link":
                        g.DrawArc(pen,2,6,8,8,85,190);g.DrawArc(pen,10,6,8,8,-95,190);
                        g.DrawLine(pen,6,10,14,10);break;
                    case "account":
                        g.DrawEllipse(pen,6,2,8,8);g.DrawArc(pen,2,12,16,12,180,180);break;
                    case "lock":
                        g.DrawRectangle(pen,4,8,12,10);g.DrawArc(pen,6,1,8,12,180,180);g.DrawLine(pen,10,12,10,14);break;
                    case "network":
                        g.DrawEllipse(pen,7,1,6,6);g.DrawEllipse(pen,1,13,6,6);g.DrawEllipse(pen,13,13,6,6);
                        g.DrawLine(pen,4,13,9,7);g.DrawLine(pen,16,13,11,7);g.DrawLine(pen,7,16,13,16);break;
                    case "eco":
                        g.DrawBezier(pen,17,2,0,4,1,15,6,16);g.DrawBezier(pen,6,16,14,20,18,11,17,2);
                        g.DrawLine(pen,2,18,12,9);break;
                    case "people":
                        g.DrawEllipse(pen,4,2,7,7);g.DrawArc(pen,1,12,13,11,181,178);
                        g.DrawArc(pen,11,3,6,6,-65,135);g.DrawArc(pen,10,12,9,10,-80,80);break;
                    case "history":
                        g.DrawArc(pen,2,2,16,16,-145,305);
                        g.DrawLines(pen,new[]{new Point(2,2),new Point(2,6),new Point(6,6)});
                        g.DrawLines(pen,new[]{new Point(10,6),new Point(10,10),new Point(13,12)});break;
                    case "next":
                        g.DrawLines(pen,new[]{new Point(7,4),new Point(13,10),new Point(7,16)});break;
                    case "updown":
                        g.DrawLine(pen,6,3,6,16);g.DrawLine(pen,14,4,14,17);
                        g.DrawLines(pen,new[]{new Point(2,7),new Point(6,3),new Point(10,7)});
                        g.DrawLines(pen,new[]{new Point(10,13),new Point(14,17),new Point(18,13)});break;
                    case "app":
                        using(var window=Rounded(new RectangleF(2,3,16,14),2))g.DrawPath(pen,window);
                        g.DrawLine(pen,2,7,18,7);g.DrawLine(pen,7,7,7,17);break;
                    case "browser":
                        g.DrawEllipse(pen,2,2,16,16);g.DrawEllipse(pen,6,2,8,16);
                        g.DrawLine(pen,2,10,18,10);break;
                    case "drive":
                        g.DrawRectangle(pen,2,10,16,6);
                        g.DrawLines(pen,new[]{new Point(2,10),new Point(5,4),new Point(15,4),new Point(18,10)});
                        g.DrawLine(pen,14,13,15,13);break;
                    case "search":
                        g.DrawEllipse(pen,2,2,12,12);
                        g.DrawLine(pen,12,12,18,18);break;
                    case "folder":
                    case "new":
                        using(var path=new GraphicsPath()){
                            path.AddLines(new Point[]{new Point(2,7),new Point(2,4),new Point(7,4),new Point(9,6),new Point(17,6),new Point(17,9),new Point(4,9),new Point(2,16),new Point(2,7)});
                            g.DrawPath(pen,path);
                        }
                        g.DrawLine(pen,2,16,16,16);g.DrawLine(pen,16,16,18,9);
                        if(name=="new"){g.DrawLine(pen,13,2,17,2);g.DrawLine(pen,15,0,15,4);}
                        break;
                    case "invite":
                        g.DrawEllipse(pen,4,2,7,7);g.DrawArc(pen,1,12,13,11,181,178);
                        g.DrawLine(pen,13,9,19,9);g.DrawLine(pen,16,6,16,12);break;
                    case "offline":
                        g.DrawLine(pen,10,2,10,12);g.DrawLines(pen,new[]{new Point(6,8),new Point(10,12),new Point(14,8)});
                        g.DrawLines(pen,new[]{new Point(2,12),new Point(2,17),new Point(18,17),new Point(18,12)});break;
                    case "settings":
                        for(int i=0;i<2;i++){
                            int a=i==0?7:13,b=i==0?6:14;
                            g.DrawLine(pen,2,b,a-2,b);g.DrawEllipse(pen,a-2,b-2,4,4);g.DrawLine(pen,a+2,b,18,b);
                        }break;
                    case "bell":
                        g.DrawArc(pen,4,3,12,12,180,180);
                        g.DrawLines(pen,new[]{new Point(4,9),new Point(4,11),new Point(2,14),new Point(18,14),new Point(16,11),new Point(16,9)});
                        g.DrawArc(pen,8,14,4,4,5,170);g.DrawLine(pen,10,1,10,3);break;
                    case "close":
                        g.DrawLine(pen,4,4,16,16);g.DrawLine(pen,16,4,4,16);break;
                }
            }
            g.Restore(old);
        }
    }

    internal sealed class MenuRenderer:ToolStripProfessionalRenderer {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e){
            e.Graphics.Clear(Surface.card);
        }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e){
            using(var border=new Pen(Surface.hoverFill))
                e.Graphics.DrawRectangle(border,0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1);
        }
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e){}
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e){
            if(!e.Item.Selected||!e.Item.Enabled)return;
            var g=e.Graphics;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            Artwork.Fill(g,Surface.hoverFill,3,0,e.Item.Width-6,e.Item.Height-1,4*g.DpiX/96f);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e){
            TextRenderer.DrawText(e.Graphics,e.Text,e.TextFont,e.TextRectangle,e.Item.Enabled?Surface.ink:Surface.disabled,e.TextFormat);
        }
        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e){
            int y=e.Item.Height/2;
            using(var line=new Pen(Surface.divider))e.Graphics.DrawLine(line,5,y,e.Item.Width-5,y);
        }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e){
            e.ArrowColor=e.Item!=null&&!e.Item.Enabled?Surface.disabled:Surface.ink;
            base.OnRenderArrow(e);
        }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e){
            var r=e.ImageRectangle;
            float s=r.Width/16f;
            if(s<=0)return;
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            using(var pen=new Pen(e.Item.Enabled?Surface.accent:Surface.disabled,1.8f*s))
                e.Graphics.DrawLines(pen,new[]{new PointF(r.X+2*s,r.Y+8*s),new PointF(r.X+6*s,r.Y+12*s),new PointF(r.X+14*s,r.Y+4*s)});
        }
    }

    internal sealed class ActionButton:Button {
        internal string Glyph;
        internal bool Subtle;
        internal PaintEventHandler Decoration;
        bool hover,held;
        public ActionButton(){
            FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;
            DoubleBuffered=true;Cursor=Cursors.Hand;UseMnemonic=false;
        }
        protected override void OnMouseEnter(EventArgs e){base.OnMouseEnter(e);hover=true;Invalidate();}
        protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hover=held=false;Invalidate();}
        protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);held=true;Invalidate();}
        protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);held=false;Invalidate();}
        protected override void OnPaintBackground(PaintEventArgs e){}
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;
            float scale=g.DpiX/96f;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            Color parent=Parent==null?Surface.surface:Parent.BackColor;
            g.Clear(BackColor==Surface.card&&!Subtle?Surface.card:parent);
            var baseColor=Subtle?parent:BackColor;
            bool primary=baseColor==Surface.primaryFill;
            var fill=!Enabled?Surface.card:held?(primary?Surface.primaryPressed:Surface.selected):
                hover?(primary?Surface.primaryHover:Surface.hoverFill):baseColor;
            Color text=!Enabled?Surface.disabled:primary?Surface.onPrimary:ForeColor;
            Artwork.ButtonFace(g,new RectangleF(.5f,.5f,Width-1.5f,Height-1.5f),scale,fill,!Subtle&&Enabled&&(primary||baseColor==Surface.secondary));
            const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.VerticalCenter;
            var rect=ClientRectangle;
            if(!String.IsNullOrEmpty(Glyph)){
                int icon=(int)(18*scale),gap=Text.Length==0?0:(int)(8*scale);
                int span=Text.Length==0?0:Math.Min(Width-icon-gap-12,TextRenderer.MeasureText(g,Text,Font,
                    new Size(Int32.MaxValue,Int32.MaxValue),flags&~TextFormatFlags.EndEllipsis).Width);
                int start=(Width-icon-gap-span)/2;
                Artwork.Glyph(g,text,Glyph,start,(Height-icon)/2,icon);
                rect.X=start+icon+gap;rect.Width=Width-rect.X-3;
            }
            if(Text.Length>0)TextRenderer.DrawText(g,Text,Font,rect,text,flags|(Glyph==null?TextFormatFlags.HorizontalCenter:0));
            if(Decoration!=null)Decoration(this,e);
            if(Focused&&ShowFocusCues)using(var pen=new Pen(primary?Surface.onPrimary:Surface.accent,1.5f))
                using(var p=Artwork.Rounded(new RectangleF(2,2,Width-5,Height-5),5*scale))g.DrawPath(pen,p);
        }
    }

    internal sealed class SpaceToggle : CheckBox {
        public SpaceToggle(){
            DoubleBuffered=true;Cursor=Cursors.Hand;AutoSize=false;UseMnemonic=false;
        }
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;
            float s=g.DpiX/96f;
            g.Clear(Parent.BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int width=(int)(40*s),height=(int)(20*s);
            int left=Width-width-2,top=(Height-height)/2;
            Artwork.Fill(g,Checked&&Enabled?Surface.primaryFill:Surface.card,left,top,width,height,height/2f);
            if(!Checked||!Enabled)using(var pen=new Pen(Enabled?Surface.muted:Surface.disabled,s))
            using(var track=Artwork.Rounded(new RectangleF(left,top,width,height),height/2f))g.DrawPath(pen,track);
            int x=left+(Checked?width-height:0);
            using(var dot=new SolidBrush(Checked&&Enabled?Surface.onPrimary:Surface.muted))
                g.FillEllipse(dot,x+4*s,top+4*s,height-8*s,height-8*s);
            var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g,Text,Font,new Rectangle(0,0,left-(int)(3*s),Height),
                Enabled?Surface.ink:Surface.muted,flags);
            if(Focused&&ShowFocusCues)using(var pen=new Pen(Surface.accent,1.3f*s))
            using(var path=Artwork.Rounded(new RectangleF(left-1,top-1,width+2,height+2),height/2f))g.DrawPath(pen,path);
        }
    }

    internal sealed class SpaceNumber : NumericUpDown {
        internal SpaceNumber(){
            BorderStyle=BorderStyle.None;
            TextAlign=HorizontalAlignment.Center;
            foreach(Control child in Controls)
                if(!(child is TextBoxBase))child.Paint+=PaintArrows;
        }
        void PaintArrows(object sender,PaintEventArgs e){
            var control=(Control)sender;
            var g=e.Graphics;
            g.Clear(Surface.secondary);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            float s=g.DpiX/96f,x=control.Width/2f;
            using(var pen=new Pen(Enabled?Surface.ink:Surface.disabled,1.3f*s))
                foreach(int dir in new[]{-1,1}){
                    float y=control.Height*(.5f+.25f*dir);
                    g.DrawLines(pen,new[]{new PointF(x-3*s,y-dir*s),new PointF(x,y+dir*s),new PointF(x+3*s,y-dir*s)});
                }
        }
    }

    internal sealed class SpaceChoice : ComboBox {
        public SpaceChoice(){
            SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.AllPaintingInWmPaint,true);
            DropDownStyle=ComboBoxStyle.DropDownList;
            DrawMode=DrawMode.OwnerDrawFixed;
            ItemHeight=24;
            Cursor=Cursors.Hand;
        }
        protected override void OnFontChanged(EventArgs e){
            base.OnFontChanged(e);
            ItemHeight=Math.Max(24,Font.Height+7);
        }
        protected override void OnDrawItem(DrawItemEventArgs e){
            if(e.Index<0||e.Index>=Items.Count)return;
            bool selected=(e.State&DrawItemState.Selected)!=0;
            var r=e.Bounds;
            Artwork.Row(e.Graphics,r,selected?Surface.selected:Surface.card);
            int pad=(int)(8*e.Graphics.DpiX/96f);
            r.Inflate(-pad,0);
            TextRenderer.DrawText(e.Graphics,GetItemText(Items[e.Index]),Font,r,Surface.ink,
                TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis);
        }
        protected override void OnSelectedIndexChanged(EventArgs e){base.OnSelectedIndexChanged(e);Invalidate();}
        protected override void OnGotFocus(EventArgs e){base.OnGotFocus(e);Invalidate();}
        protected override void OnLostFocus(EventArgs e){base.OnLostFocus(e);Invalidate();}
        protected override void OnPaint(PaintEventArgs e){
            var g=e.Graphics;
            g.Clear(Parent.BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            var s=g.DpiX/96f;
            var color=Enabled?Surface.ink:Surface.muted;
            Artwork.ButtonFace(g,new RectangleF(.5f,.5f,Width-1.5f,Height-1.5f),s,
                Focused?Surface.selected:Enabled?Surface.secondary:Surface.card,Enabled);
            var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(g,Text,Font,new Rectangle((int)(10*s),0,Width-(int)(35*s),Height),color,flags);
            using(var pen=new Pen(color,1.5f*s)){
                float x=Width-17*s,y=Height/2f;
                g.DrawLines(pen,new[]{new PointF(x-4*s,y-2*s),new PointF(x,y+2*s),new PointF(x+4*s,y-2*s)});
            }
        }
    }
}
