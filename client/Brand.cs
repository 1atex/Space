using System.Drawing;
using System.Drawing.Drawing2D;

namespace SpaceDrive
{
    internal static class Brand
    {
        internal static void Draw(Graphics g, RectangleF bounds)
        {
            var state = g.Save();
            try
            {
                float scale = System.Math.Min(bounds.Width, bounds.Height) / 48f;
                g.TranslateTransform(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
                g.ScaleTransform(scale, scale);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TranslateTransform(-24, -24);
                using (var path = new GraphicsPath())
                using (var fill = new LinearGradientBrush(new Point(8, 5), new Point(27, 42),
                    Color.FromArgb(86, 232, 253), Color.FromArgb(65, 83, 237)))
                {
                    fill.WrapMode = WrapMode.TileFlipXY;
                    path.AddLine(5, 6, 13, 6);
                    path.AddBezier(13, 6, 16, 6, 18, 7, 19, 10);
                    path.AddLine(19, 10, 29, 32);
                    path.AddLine(29, 32, 26, 41);
                    path.AddLine(26, 41, 20, 41);
                    path.AddBezier(20, 41, 18, 41, 16, 39, 15, 37);
                    path.AddLine(15, 37, 3, 10);
                    path.AddBezier(3, 10, 2, 8, 3, 6, 5, 6);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
                using (var path = new GraphicsPath())
                using (var fill = new LinearGradientBrush(new Point(35, 5), new Point(16, 42),
                    Color.FromArgb(83, 244, 227), Color.FromArgb(65, 148, 255)))
                {
                    fill.WrapMode = WrapMode.TileFlipXY;
                    path.AddBezier(17, 40, 19, 41, 21, 38, 22, 35);
                    path.AddLine(22, 35, 32, 10);
                    path.AddBezier(32, 10, 33, 7, 35, 6, 38, 6);
                    path.AddLine(38, 6, 44, 6);
                    path.AddBezier(44, 6, 46, 6, 47, 8, 46, 10);
                    path.AddLine(46, 10, 34, 38);
                    path.AddBezier(34, 38, 33, 41, 31, 43, 27, 43);
                    path.AddLine(27, 43, 22, 43);
                    path.AddBezier(22, 43, 20, 43, 18, 42, 17, 40);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
                using (var path = new GraphicsPath())
                using (var fill = new LinearGradientBrush(new Point(20, 4), new Point(30, 18),
                    Color.FromArgb(101, 219, 255), Color.FromArgb(73, 131, 253)))
                {
                    fill.WrapMode = WrapMode.TileFlipXY;
                    path.AddLine(22, 6, 29, 6);
                    path.AddBezier(29, 6, 30, 6, 30, 7, 30, 8);
                    path.AddLine(30, 8, 26, 17);
                    path.AddBezier(26, 17, 25, 19, 24, 19, 23, 17);
                    path.AddLine(23, 17, 20, 9);
                    path.AddBezier(20, 9, 19, 7, 20, 6, 22, 6);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
            }
            finally { g.Restore(state); }
        }
    }
}
