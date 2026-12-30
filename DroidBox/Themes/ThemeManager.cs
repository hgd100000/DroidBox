using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DroidBox.Core;
using Microsoft.Win32;

namespace DroidBox.Themes;

public static class ThemeManager
{
    public static void Apply(AppThemeMode mode, Window? window = null)
    {
        bool isDark = mode switch
        {
            AppThemeMode.Dark => true,
            AppThemeMode.Light => false,
            _ => IsSystemDark()
        };

        var res = Application.Current.Resources;
        if (isDark)
        {
            SetBrush(res, "AppBgBrush", "#1E1E1E");
            SetBrush(res, "SidebarBgBrush", "#252526");
            SetBrush(res, "CardBgBrush", "#252526");
            SetBrush(res, "SurfaceAltBrush", "#333337");
            SetBrush(res, "BorderBrushSubtle", "#45454A");
            SetBrush(res, "TextPrimaryBrush", "#F1F1F1");
            SetBrush(res, "TextSecondaryBrush", "#B0B0B0");
            SetBrush(res, "AccentBrush", "#3EA6D0");
            SetBrush(res, "AccentHoverBrush", "#54B5DC");
            SetBrush(res, "AccentSoftBrush", "#1E3A4C");
            SetBrush(res, "DangerBrush", "#F48771");
            SetBrush(res, "ButtonBgBrush", "#333337");
            SetBrush(res, "ButtonHoverBrush", "#3E3E42");
            SetBrush(res, "TerminalBgBrush", "#0C0C0C");
            SetBrush(res, "TerminalFgBrush", "#DCDCDC");
        }
        else
        {
            SetBrush(res, "AppBgBrush", "#F0F0F0");
            SetBrush(res, "SidebarBgBrush", "#E6E6E6");
            SetBrush(res, "CardBgBrush", "#FFFFFF");
            SetBrush(res, "SurfaceAltBrush", "#F7F7F7");
            SetBrush(res, "BorderBrushSubtle", "#CCCCCC");
            SetBrush(res, "TextPrimaryBrush", "#000000");
            SetBrush(res, "TextSecondaryBrush", "#555555");
            SetBrush(res, "AccentBrush", "#00658C");
            SetBrush(res, "AccentHoverBrush", "#005272");
            SetBrush(res, "AccentSoftBrush", "#E5F1FB");
            SetBrush(res, "DangerBrush", "#B00020");
            SetBrush(res, "ButtonBgBrush", "#E1E1E1");
            SetBrush(res, "ButtonHoverBrush", "#D4E4F2");
            SetBrush(res, "TerminalBgBrush", "#0C0C0C");
            SetBrush(res, "TerminalFgBrush", "#CCCCCC");
        }

        if (window != null)
            TrySetDarkTitleBar(window, isDark);
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            return val is int i && i == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TrySetDarkTitleBar(Window window, bool useDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int enabled = useDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int));
        }
        catch
        {
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
