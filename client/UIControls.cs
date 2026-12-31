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

        internal static void Glyph(Graphics g,Color c,string name,float x,float y,float span) {
            var old=g.Save();g.TranslateTransform(x,y);g.ScaleTransform(span/20f,span/20f);
            using(var pen=new Pen(c,1.65f)) {
                pen.StartCap=pen.EndCap=LineCap.Round;pen.LineJoin=LineJoin.Round;
                switch(name) {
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

    internal sealed class OrbitButton:Button {
        internal string Glyph;
        internal bool Subtle;
        internal PaintEventHandler Decoration;
        bool hover,held;
        public OrbitButton(){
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
            g.Clear(parent);
            var baseColor=Subtle?parent:BackColor;
            var fill=!Enabled?Surface.secondary:held?ControlPaint.Dark(baseColor,.11f):hover?ControlPaint.Light(baseColor,.12f):baseColor;
            Color text=Enabled?ForeColor:Color.FromArgb(141,155,177);
            Artwork.Fill(g,fill,0,0,Width-1,Height-1,8*scale);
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
            if(Focused&&ShowFocusCues)using(var pen=new Pen(Surface.accent,1.5f))
                using(var p=Artwork.Rounded(new RectangleF(1,1,Width-3,Height-3),7*scale))g.DrawPath(pen,p);
        }
    }
}
