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
                using (var fill = new LinearGradientBrush(new Point(6, 19), new Point(43, 32),
                    Color.FromArgb(71, 55, 221), Color.FromArgb(41, 184, 255)))
                {
                    fill.WrapMode = WrapMode.TileFlipXY;
                    path.AddBezier(5, 18, 5, 10, 12, 5, 20, 5);
                    path.AddLine(20, 5, 32, 5);
                    path.AddLine(32, 5, 28, 14);
                    path.AddLine(28, 14, 17, 14);
                    path.AddBezier(17, 14, 13, 14, 13, 19, 17, 19);
                    path.AddLine(17, 19, 30, 19);
                    path.AddBezier(30, 19, 38, 19, 43, 23, 43, 30);
                    path.AddBezier(43, 30, 43, 38, 36, 43, 28, 43);
                    path.AddLine(28, 43, 16, 43);
                    path.AddLine(16, 43, 20, 34);
                    path.AddLine(20, 34, 31, 34);
                    path.AddBezier(31, 34, 35, 34, 35, 29, 31, 29);
                    path.AddLine(31, 29, 18, 29);
                    path.AddBezier(18, 29, 10, 29, 5, 25, 5, 18);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
                using (var path = new GraphicsPath())
                using (var fill = new LinearGradientBrush(new Point(9, 22), new Point(32, 1),
                    Color.FromArgb(40, 93, 234), Color.FromArgb(103, 245, 255)))
                {
                    fill.WrapMode = WrapMode.TileFlipXY;
                    path.AddBezier(5, 18, 5, 9, 12, 3, 21, 3);
                    path.AddLine(21, 3, 41, 3);
                    path.AddBezier(41, 3, 43, 3, 44, 5, 43, 7);
                    path.AddLine(43, 7, 39, 11);
                    path.AddBezier(39, 11, 37, 14, 35, 14, 31, 14);
                    path.AddLine(31, 14, 17, 14);
                    path.AddBezier(17, 14, 10, 14, 8, 20, 9, 26);
                    path.AddBezier(9, 26, 6, 24, 5, 21, 5, 18);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
                using (var path = new GraphicsPath())
                using (var fill = new LinearGradientBrush(new Point(39, 24), new Point(17, 48),
                    Color.FromArgb(83, 66, 220), Color.FromArgb(83, 187, 255)))
                {
                    fill.WrapMode = WrapMode.TileFlipXY;
                    path.AddBezier(43, 30, 43, 39, 36, 45, 27, 45);
                    path.AddLine(27, 45, 7, 45);
                    path.AddBezier(7, 45, 5, 45, 4, 43, 5, 41);
                    path.AddLine(5, 41, 9, 37);
                    path.AddBezier(9, 37, 11, 34, 13, 34, 17, 34);
                    path.AddLine(17, 34, 31, 34);
                    path.AddBezier(31, 34, 38, 34, 40, 28, 39, 22);
                    path.AddBezier(39, 22, 42, 24, 43, 27, 43, 30);
                    path.CloseFigure();
                    g.FillPath(fill, path);
                }
            }
            finally { g.Restore(state); }
        }
    }
}
