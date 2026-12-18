using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace VkMusic.Desktop.Services;

public static partial class ThemeManager
{
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyTheme(string theme, Window? window = null)
    {
        bool isLight = string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase);
        var res = System.Windows.Application.Current.Resources;

        if (isLight)
        {
            SetBrush(res, "BgPrimaryBrush", Color.FromRgb(0xF5, 0xF7, 0xFA));
            SetBrush(res, "BgSecondaryBrush", Color.FromRgb(0xEB, 0xEE, 0xF5));
            SetBrush(res, "BgCardBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "BgHoverBrush", Color.FromRgb(0xE2, 0xE8, 0xF0));
            SetBrush(res, "BorderSubtleBrush", Color.FromRgb(0xD1, 0xD5, 0xDB));
            SetBrush(res, "TextPrimaryBrush", Color.FromRgb(0x11, 0x18, 0x27));
            SetBrush(res, "TextSecondaryBrush", Color.FromRgb(0x4B, 0x55, 0x63));
        }
        else
        {
            SetBrush(res, "BgPrimaryBrush", Color.FromRgb(0x0D, 0x0F, 0x14));
            SetBrush(res, "BgSecondaryBrush", Color.FromRgb(0x12, 0x15, 0x1E));
            SetBrush(res, "BgCardBrush", Color.FromRgb(0x16, 0x19, 0x22));
            SetBrush(res, "BgHoverBrush", Color.FromRgb(0x24, 0x29, 0x38));
            SetBrush(res, "BorderSubtleBrush", Color.FromRgb(0x24, 0x2A, 0x3A));
            SetBrush(res, "TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6));
            SetBrush(res, "TextSecondaryBrush", Color.FromRgb(0x9C, 0xA3, 0xAF));
        }

        if (window is not null)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int dark = isLight ? 0 : 1;
                _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            }
        }
    }

    public static void ApplyAccent(Color color)
    {
        var res = System.Windows.Application.Current.Resources;
        SetBrush(res, "DynamicAccentBrush", color);
    }

    public static Color ParseHexColor(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var converted = System.Windows.Media.ColorConverter.ConvertFromString(hex);
                if (converted is Color c)
                    return c;
            }
        }
        catch { }
        return Color.FromRgb(0x3B, 0x82, 0xF6);
    }

    private static void SetBrush(ResourceDictionary res, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }
}
