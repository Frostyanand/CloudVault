using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CloudVault.Tray.Services;

/// <summary>Draws the five tray icons (spec 20.1) at run time: a cloud plus a small symbol for the state.</summary>
public static class IconFactory
{
    private static readonly Dictionary<TrayState, BitmapSource> Cache = new();

    public static BitmapSource For(TrayState s)
    {
        if (Cache.TryGetValue(s, out var c)) return c;
        var bmp = Render(s); bmp.Freeze(); return Cache[s] = bmp;
    }

    private static readonly Dictionary<TrayState, byte[]> IconBytes = new();

    /// <summary>
    /// A real .ico (PNG-compressed) for the notification area. Every call returns a NEW Icon: the tray control disposes the icon it
    /// is replaced with, so handing out a cached Icon object crashed the next time that state came back (for example Not running, Synced, Not running).
    /// </summary>
    public static System.Drawing.Icon IconFor(TrayState s)
    {
        lock (IconBytes) { if (!IconBytes.TryGetValue(s, out var cached)) IconBytes[s] = cached = BuildIcoBytes(s); return new System.Drawing.Icon(new MemoryStream(cached)); }
    }

    private static byte[] BuildIcoBytes(TrayState s)
    {
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(For(s)));
        using var png = new MemoryStream(); enc.Save(png);
        using var ico = new MemoryStream(); using var w = new BinaryWriter(ico);
        w.Write((short)0); w.Write((short)1); w.Write((short)1);                // header: 1 image
        w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); // 64x64 stored as 0? use explicit below
        w.Write((short)1); w.Write((short)32); w.Write((int)png.Length); w.Write(22);
        w.Write(png.ToArray()); w.Flush();
        var bytes = ico.ToArray(); bytes[6] = 64; bytes[7] = 64;               // width, height
        return bytes;
    }

    private static Geometry Cloud()
    {
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        g.Children.Add(new EllipseGeometry(new Point(22, 40), 14, 14));
        g.Children.Add(new EllipseGeometry(new Point(38, 29), 17, 17));
        g.Children.Add(new EllipseGeometry(new Point(50, 41), 12, 12));
        g.Children.Add(new RectangleGeometry(new Rect(22, 38, 28, 16)));
        return g;
    }

    private static BitmapSource Render(TrayState s)
    {
        var (body, badge) = s switch
        {
            TrayState.Synced => (Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x16, 0xA3, 0x4A)),
            TrayState.Syncing => (Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x25, 0x63, 0xEB)),
            TrayState.Paused => (Color.FromRgb(0x6B, 0x72, 0x80), Color.FromRgb(0x47, 0x55, 0x69)),
            TrayState.Attention => (Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0xF5, 0x9E, 0x0B)),
            TrayState.Offline => (Color.FromRgb(0x6B, 0x72, 0x80), Color.FromRgb(0xDC, 0x26, 0x26)),
            _ => (Color.FromRgb(0x9C, 0xA3, 0xAF), Color.FromRgb(0x9C, 0xA3, 0xAF)),
        };
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawGeometry(new SolidColorBrush(body), null, Cloud());
            var white = new Pen(Brushes.White, 5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            switch (s)
            {
                case TrayState.Synced: dc.DrawGeometry(null, white, Geometry.Parse("M 27,42 L 35,50 L 49,33")); break;
                case TrayState.Syncing:
                    dc.DrawGeometry(null, new Pen(Brushes.White, 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, Geometry.Parse("M 30,34 L 30,50 M 24,40 L 30,33 L 36,40 M 44,50 L 44,34 M 38,44 L 44,51 L 50,44"));
                    break;
                case TrayState.Paused: dc.DrawRoundedRectangle(Brushes.White, null, new Rect(28, 33, 6, 18), 2, 2); dc.DrawRoundedRectangle(Brushes.White, null, new Rect(40, 33, 6, 18), 2, 2); break;
                case TrayState.Attention:
                    dc.DrawRoundedRectangle(new SolidColorBrush(badge), null, new Rect(40, 4, 22, 22), 11, 11);
                    dc.DrawRoundedRectangle(Brushes.White, null, new Rect(49, 8, 4, 9), 2, 2); dc.DrawEllipse(Brushes.White, null, new Point(51, 21), 2.4, 2.4);
                    break;
                case TrayState.Offline:
                    dc.DrawGeometry(null, new Pen(new SolidColorBrush(badge), 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, Geometry.Parse("M 12,56 L 56,14"));
                    break;
                default: dc.DrawGeometry(null, white, Geometry.Parse("M 28,34 L 46,50 M 46,34 L 28,50")); break;
            }
        }
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }
}
