using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace SpaceDrive
{
    internal sealed class TrayEntry
    {
        internal readonly string Label, Glyph;
        internal readonly Action Invoke;
        internal readonly List<TrayEntry> Children = new List<TrayEntry>();
        internal bool Enabled = true;
        internal bool? Mark;
        internal string Keywords;
        internal Action Populate;

        internal TrayEntry(string label, string glyph, Action invoke = null)
        {
            Label = label;
            Glyph = glyph;
            Invoke = invoke;
        }

        internal TrayEntry Add(string label, string glyph, Action invoke = null)
        {
            var entry = new TrayEntry(label, glyph, invoke);
            Children.Add(entry);
            return entry;
        }

        internal IEnumerable<TrayEntry> Find(string query)
        {
            foreach (var child in Children)
            {
                if ((child.Label + " " + child.Keywords).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    yield return child;
                if (!child.Enabled || child.Populate != null) continue;
                foreach (var hit in child.Find(query)) yield return hit;
            }
        }

        public override string ToString() { return Label; }
    }

    internal sealed partial class TrayMenu : Form
    {
        readonly TrayEntry root;
        readonly Stack<TrayEntry> pages = new Stack<TrayEntry>();
        readonly ActionButton back, close, drive, app;
        readonly TextBox search;
        readonly Label placeholder, title, version;
        readonly ListBox list;
        readonly Font strong, normal, small;
        readonly Rectangle work;
        readonly Point anchor;
        readonly Rectangle? panel;
        int scale = 96;
        int U(int n) { return (int)Math.Round(n * scale / 96.0); }

        internal TrayMenu(TrayEntry commands, Point cursor, Rectangle? parent)
        {
            root = commands;
            anchor = cursor;
            panel = parent;
            work = Screen.FromPoint(cursor).WorkingArea;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            BackColor = Surface.surface;
            ForeColor = Surface.ink;
            Text = Lang.T("Меню Veldisk", "Veldisk menu");
            Location = cursor;
            strong = new Font("Segoe UI Semibold", 11);
            normal = new Font("Segoe UI", 10);
            small = new Font("Segoe UI", 9);
            Font = normal;
            search = new TextBox { BorderStyle = BorderStyle.None, BackColor = Surface.card, ForeColor = Surface.ink,
                MaxLength = 100, AccessibleName = Lang.T("Найти команду", "Find a command"), TabIndex = 0 };
            placeholder = new Label { BackColor = Surface.card, ForeColor = Surface.muted,
                Text = search.AccessibleName, TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.IBeam };
            title = new Label { Font = strong, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false };
            version = new Label { Font = small, Text = Installation.Version, ForeColor = Surface.muted,
                TextAlign = ContentAlignment.MiddleRight };
            list = new ListBox { BorderStyle = BorderStyle.None, IntegralHeight = false, BackColor = BackColor,
                DrawMode = DrawMode.OwnerDrawFixed, TabIndex = 3, AccessibleName = Text, ForeColor = ForeColor };
            Controls.AddRange(new Control[]{title,version,search,placeholder,list});
            back = ButtonFor("", "back", 4, Back);
            back.AccessibleName = Lang.T("Назад", "Back");
            close = ButtonFor("", "close", 5, Close);
            close.AccessibleName = Lang.T("Закрыть", "Close");
            drive = ButtonFor(root.Children[0].Label,"folder",1,delegate { Pick(root.Children[0]); });
            app = ButtonFor(root.Children[1].Label,"app",2,delegate { Pick(root.Children[1]); });
            app.BackColor = Surface.primaryFill;
            app.ForeColor = Surface.onPrimary;
            list.DrawItem += DrawCommand;
            list.MouseMove += delegate(object sender, MouseEventArgs e) {
                int i = list.IndexFromPoint(e.Location);
                if (i >= 0 && i < list.Items.Count && list.SelectedIndex != i) list.SelectedIndex = i;
            };
            list.MouseUp += delegate(object sender, MouseEventArgs e) {
                int i = list.IndexFromPoint(e.Location);
                if (e.Button == MouseButtons.Left && i >= 0 && i < list.Items.Count) Pick((TrayEntry)list.Items[i]);
            };
            placeholder.Click += delegate { search.Focus(); };
            MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Y>=U(91) && e.Y<=U(126)) search.Focus();
            };
            search.TextChanged += delegate { RefreshPage(); };
            search.Enter += delegate { Invalidate(); };
            search.Leave += delegate { Invalidate(); };
            Deactivate += delegate { if (Visible) Close(); };
        }

        ActionButton ButtonFor(string text, string glyph, int order, Action invoke)
        {
            var b = new ActionButton { Text = text, Glyph = glyph, BackColor = Surface.secondary,
                ForeColor = Surface.ink, TabIndex = order, Subtle = text.Length == 0 };
            b.Click += delegate { invoke(); };
            Controls.Add(b);
            return b;
        }

        internal static Point Placement(Rectangle area, Point cursor, Rectangle? panelBounds, Size size, int gap)
        {
            int x = cursor.X, y = cursor.Y;
            if (panelBounds.HasValue) {
                var p = panelBounds.Value;
                x = p.Right + gap + size.Width <= area.Right ? p.Right + gap :
                    p.Left - gap - size.Width >= area.Left ? p.Left - gap - size.Width :
                    p.Left + (p.Width - size.Width) / 2;
                y = p.Top;
            } else {
                if (x + size.Width > area.Right) x -= size.Width;
                if (y + size.Height > area.Bottom) y -= size.Height;
            }
            return new Point(Math.Max(area.Left, Math.Min(area.Right-size.Width,x)),
                Math.Max(area.Top, Math.Min(area.Bottom-size.Height,y)));
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            using (var g = CreateGraphics()) scale = (int)Math.Round(g.DpiX);
            int width = Math.Min(U(372), work.Width - U(12));
            int row = U(36);
            list.ItemHeight = row;
            int rows = Math.Max(1, Math.Min(Math.Max(9,root.Children.Count-2),(work.Height-U(159))/row));
            ClientSize = new Size(width,U(139)+row*rows);
            Location = Placement(work,anchor,panel,Size,U(8));
            back.SetBounds(U(8),U(6),U(32),U(32));
            close.SetBounds(width-U(42),U(6),U(32),U(32));
            version.SetBounds(width-U(122),U(6),U(72),U(32));
            drive.SetBounds(U(13),U(46),U(139),U(36));
            app.SetBounds(U(159),U(46),width-U(172),U(36));
            search.SetBounds(U(46),U(99),width-U(66),search.PreferredHeight);
            placeholder.SetBounds(U(49),search.Top,width-U(71),search.Height);
            placeholder.BringToFront();
            list.SetBounds(U(7),U(131),width-U(14),rows*row);
            RefreshPage();
            ActiveControl = search;
        }

        void RefreshPage()
        {
            string query = search.Text.Trim();
            bool home = pages.Count==0 && query.Length==0;
            var page = pages.Count==0 ? root : pages.Peek();
            back.Visible = !home;
            version.Visible = home;
            title.SetBounds(U(home?16:44), U(5), Width-U(home?142:90), U(34));
            title.Text = query.Length==0 ? page.Label : Lang.T("Результаты", "Results");
            placeholder.Visible = search.Text.Length==0;
            search.Width = search.Text.Length==0 ? U(3) : Width-U(66);
            list.BeginUpdate();
            try {
                list.Items.Clear();
                IEnumerable<TrayEntry> rows = query.Length!=0 ? root.Find(query) :
                    home ? root.Children.Skip(2) : page.Children;
                foreach (var item in rows) list.Items.Add(item);
                if (list.Items.Count==0) list.Items.Add(new TrayEntry(Lang.T("Команда не найдена", "No matching commands"),"search"){Enabled=false});
                list.SelectedIndex = query.Length==0 ? -1 : 0;
                list.TopIndex = 0;
                int count=Math.Max(1,Math.Min(Math.Min(Math.Max(9,root.Children.Count-2),list.Items.Count),(work.Height-U(159))/list.ItemHeight));
                list.Height = count*list.ItemHeight;
                Height = U(139)+list.Height;
            } finally { list.EndUpdate(); }
        }

        void Back()
        {
            if (search.Text.Length!=0) search.Clear();
            else if (pages.Count!=0) { pages.Pop(); RefreshPage(); }
            else { Close(); return; }
            search.Focus();
        }

        void Pick(TrayEntry item)
        {
            if (item == null || !item.Enabled) return;
            if (item.Invoke != null) {
                Close();
                item.Invoke();
                return;
            }
            if (item.Populate!=null) {
                item.Children.Clear();
                item.Populate();
            }
            if (item.Children.Count==0 || IsDisposed) return;
            if (search.TextLength!=0) pages.Clear();
            pages.Push(item);
            search.Clear();
            RefreshPage();
            search.Focus();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key==Keys.Escape || key==(Keys.Alt|Keys.Left) || key==Keys.Back && search.TextLength==0 && pages.Count>0) {
                Back(); return true;
            }
            if (key==(Keys.Control|Keys.F)) {search.Focus();search.SelectAll();return true;}
            if (key==Keys.Down || key==Keys.Up) {
                int n=list.Items.Count;
                if(n>0)list.SelectedIndex=(list.SelectedIndex<0 && key==Keys.Up)?n-1:
                    (list.SelectedIndex+(key==Keys.Up?-1:1)+n)%n;
                list.Focus();
                return true;
            }
            if ((key==Keys.Enter || key==Keys.Right && list.Focused) && (list.Focused || search.Focused)) {
                if (list.SelectedIndex>=0)Pick(list.SelectedItem as TrayEntry);
                return true;
            }
            return base.ProcessCmdKey(ref msg,key);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g=e.Graphics;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            using(var edge=new Pen(Surface.hoverFill))g.DrawRectangle(edge,0,0,Width-1,Height-1);
            Artwork.Field(g,new RectangleF(U(13),U(91),Width-U(26),U(35)),scale/96f,Surface.card,search.Focused);
            Artwork.Glyph(g,Surface.muted,"search",U(23),U(100),U(16));
        }

        void DrawCommand(object sender, DrawItemEventArgs e)
        {
            if (e.Index<0 || e.Index>=list.Items.Count)return;
            var item=(TrayEntry)list.Items[e.Index];
            var r=e.Bounds;
            var g=e.Graphics;
            bool active=item.Enabled && (e.State&DrawItemState.Selected)!=0;
            Artwork.Row(g,r,active?Surface.selected:BackColor);
            Color fg=item.Enabled?Surface.ink:Surface.disabled;
            int top=r.Y+(r.Height-U(17))/2;
            Artwork.Glyph(g,item.Enabled?Surface.accent:Surface.disabled,item.Glyph,U(12),top,U(17));
            const TextFormatFlags flags=TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis|
                TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter;
            if(pages.Count==0 && search.TextLength==0 && !active && (item.Glyph=="refresh" || item.Glyph=="folder"))
                using(var line=new Pen(Surface.divider))g.DrawLine(line,U(9),r.Y,r.Right-U(9),r.Y);
            bool group=item.Invoke==null && item.Enabled;
            var text=new Rectangle(U(40),r.Y,r.Width-U(group || item.Mark.HasValue?76:49),r.Height);
            TextRenderer.DrawText(g,item.Label,normal,text,fg,flags);
            if(group)Artwork.Glyph(g,Surface.muted,"next",r.Right-U(28),top+U(2),U(13));
            if(item.Mark.HasValue) {
                bool on=item.Mark.Value;
                Artwork.Fill(g,on?Surface.primaryFill:Surface.hoverFill,r.Right-U(37),top,U(28),U(17),U(9));
                Artwork.Fill(g,on?Surface.onPrimary:Surface.muted,r.Right-U(on?25:34),top+U(3),U(11),U(11),U(6));
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if(disposing) { strong.Dispose(); normal.Dispose(); small.Dispose(); }
        }
    }
}
