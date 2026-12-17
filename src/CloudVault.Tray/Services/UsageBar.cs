using System.Windows;
using System.Windows.Media;

namespace CloudVault.Tray.Services;

/// <summary>Stacked storage bar: Drive files / Gmail + Photos / Trash / Free (spec 20.2).</summary>
public sealed class UsageBar : FrameworkElement
{
    public static readonly DependencyProperty DriveProperty = Reg(nameof(Drive)), OtherProperty = Reg(nameof(Other)), TrashProperty = Reg(nameof(Trash));
    private static DependencyProperty Reg(string n) => DependencyProperty.Register(n, typeof(double), typeof(UsageBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Drive { get => (double)GetValue(DriveProperty); set => SetValue(DriveProperty, value); }
    public double Other { get => (double)GetValue(OtherProperty); set => SetValue(OtherProperty, value); }
    public double Trash { get => (double)GetValue(TrashProperty); set => SetValue(TrashProperty, value); }
    public UsageBar() { Height = 10; }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight; if (w <= 0) return;
        Brush Get(string k) => (Brush)(TryFindResource(k) ?? Brushes.Gray);
        var clip = new RectangleGeometry(new Rect(0, 0, w, h), h / 2, h / 2); dc.PushClip(clip);
        dc.DrawRectangle(Get("BarFree"), null, new Rect(0, 0, w, h));
        double x = 0;
        foreach (var (frac, key) in new[] { (Drive, "BarDrive"), (Other, "BarOther"), (Trash, "BarTrash") })
        {
            var seg = Math.Clamp(frac, 0, 1) * w; if (seg < 1 && frac > 0) seg = 1;
            dc.DrawRectangle(Get(key), null, new Rect(x, 0, Math.Min(seg, w - x), h)); x += seg;
        }
        dc.Pop();
    }
}
