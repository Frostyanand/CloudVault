using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace CloudVault.Tray.Services;

/// <summary>Brushes that follow the Windows light/dark setting (spec 20.2).</summary>
public static class Theme
{
    public static bool IsLight()
    {
        try { return (int)(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) ?? 1) != 0; }
        catch { return true; }
    }

    private static SolidColorBrush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }

    public static void Apply(Application app)
    {
        var light = IsLight(); var r = app.Resources;
        r["CardBg"] = B(light ? "#FFFFFF" : "#2B2B2B");
        r["CardBorder"] = B(light ? "#E3E3E3" : "#3C3C3C");
        r["MutedText"] = B(light ? "#6B6B6B" : "#A8A8A8");
        r["PanelBg"] = B(light ? "#F3F3F3" : "#202020");
        r["ChipOkBg"] = B(light ? "#DCF5E4" : "#1E4A31");
        r["ChipBusyBg"] = B(light ? "#DCE9FD" : "#1F3C6B");
        r["ChipWarnBg"] = B(light ? "#FDEBC8" : "#6B4A12");
        r["ChipOffBg"] = B(light ? "#E6E6E6" : "#444444");
        r["BarDrive"] = B("#3B82F6"); r["BarOther"] = B("#F59E0B"); r["BarTrash"] = B("#EF4444"); r["BarFree"] = B(light ? "#E5E7EB" : "#3A3A3A");
        r["AccentBrush"] = B("#3B82F6");
    }
}
