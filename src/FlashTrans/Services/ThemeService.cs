using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using FlashTrans.Core;
using FlashTrans.Interop;
using Microsoft.Win32;

namespace FlashTrans.Services;

/// <summary>主题与强调色切换：替换合并字典的第一项，其余控件样式通过 DynamicResource 自动跟随。</summary>
public static class ThemeService
{
    static AppTheme _requested = AppTheme.Dark;
    static AppTheme _current = AppTheme.Dark;

    /// <summary>当前实际生效的深浅色（只可能是 Dark 或 Light）。</summary>
    public static AppTheme EffectiveTheme => _current;

    /// <summary>探测当前 Windows 应用主题偏好；读取失败时回退深色。</summary>
    public static AppTheme DetectSystemTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v != 0 ? AppTheme.Light : AppTheme.Dark;
        }
        catch { /* 忽略注册表读取异常，沿用深色。 */ }
        return AppTheme.Dark;
    }

    public static AppTheme ResolveEffectiveTheme(AppTheme theme)
        => theme == AppTheme.System ? DetectSystemTheme() : theme;

    public static void Apply(AppSettings s)
    {
        ApplyTheme(s.Theme);
        ApplyAccent(s.AccentColor);
        ApplyFont(s);
    }

    const string Pack = "pack://application:,,,/FlashTrans;component/Themes/";

    public static void ApplyTheme(AppTheme theme)
    {
        _requested = theme;
        var effective = ResolveEffectiveTheme(theme);

        var dicts = Application.Current.Resources.MergedDictionaries;
        // 绝对 pack URI：换宿主程序（例如自测程序）也能定位到资源
        var next = new ResourceDictionary { Source = new Uri(Pack + Name(effective), UriKind.Absolute) };

        // 约定：[0] 是配色，[1] 是控件样式。缺了就补上，保证任何宿主里都有完整样式。
        if (dicts.Count > 0) dicts[0] = next;
        else dicts.Add(next);
        if (dicts.Count < 2)
            dicts.Add(new ResourceDictionary { Source = new Uri(Pack + "Controls.xaml", UriKind.Absolute) });

        _current = effective;
        SyncOpenWindowsDwm();
    }

    /// <summary>系统深浅色切换时刷新主题（仅在配置为“跟随系统”时触发重绘）。</summary>
    public static bool RefreshIfFollowingSystem(AppSettings s)
    {
        if (s.Theme != AppTheme.System && _requested != AppTheme.System) return false;
        var next = DetectSystemTheme();
        if (next == _current) return false;
        ApplyTheme(AppTheme.System);
        ApplyAccent(s.AccentColor);
        return true;
    }

    /// <summary>
    /// 为无边框窗口接入系统原生质感：
    /// - Win11：通过 DWM 启用硬件圆角与原生窗口阴影；
    /// - Win10：通过 1px 底边扩展激活 DWM 原生柔和外投影（不画彩色顶边）；
    /// - 全平台同步 DWM 深浅色模式。
    /// </summary>
    public static void AttachWindowChrome(Window window, bool smallRadius = false)
    {
        void ApplyNow()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            ApplyDwmDarkMode(hwnd, _current == AppTheme.Dark);
            if (window.AllowsTransparency) return;

            if (Environment.OSVersion.Version.Build >= 22000)
            {
                var corner = smallRadius ? Win32.DWMWCP_ROUNDSMALL : Win32.DWMWCP_ROUND;
                _ = Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            }
            else
            {
                // Win10 下对不透明 WindowChrome 窗口扩展 1px 底部玻璃边距即可获得系统柔和外投影。
                var margins = new MARGINS { Left = 0, Right = 0, Top = 0, Bottom = 1 };
                _ = Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) ApplyNow();
        else window.SourceInitialized += (_, _) => ApplyNow();
    }

    /// <summary>为使用系统原生标题栏的窗口同步 DWM 深浅色标题栏，避免深色主题下弹出白顶栏。</summary>
    public static void AttachDwmTitleBar(Window window)
    {
        void ApplyNow()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero) ApplyDwmDarkMode(hwnd, _current == AppTheme.Dark);
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) ApplyNow();
        else window.SourceInitialized += (_, _) => ApplyNow();
    }

    static void SyncOpenWindowsDwm()
    {
        var app = Application.Current;
        if (app is null) return;
        var dark = _current == AppTheme.Dark;
        foreach (Window w in app.Windows)
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd != IntPtr.Zero) ApplyDwmDarkMode(hwnd, dark);
        }
    }

    static void ApplyDwmDarkMode(IntPtr hwnd, bool dark)
    {
        var value = dark ? 1 : 0;
        _ = Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
    }

    static string Name(AppTheme theme) => theme == AppTheme.Light ? "Light.xaml" : "Dark.xaml";

    public static void ApplyAccent(string hex)
    {
        var color = Parse(hex, Color.FromRgb(0x4C, 0x8D, 0xFF));
        var res = Application.Current.Resources;
        res["Accent"] = new SolidColorBrush(color);
        res["AccentDim"] = new SolidColorBrush(Shade(color, 0.84));
        res["AccentSoft"] = new SolidColorBrush(Color.FromArgb(
            _current == AppTheme.Light ? (byte)0x22 : (byte)0x30, color.R, color.G, color.B));
    }

    static void ApplyFont(AppSettings s)
    {
        var res = Application.Current.Resources;
        res["BaseFontSize"] = s.FontSize;
    }

    public static Color Parse(string hex, Color fallback)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            var o = ColorConverter.ConvertFromString(hex.Trim());
            return o is Color c ? c : fallback;
        }
        catch { return fallback; }
    }

    static Color Shade(Color c, double factor) => Color.FromRgb(
        (byte)Math.Clamp(c.R * factor, 0, 255),
        (byte)Math.Clamp(c.G * factor, 0, 255),
        (byte)Math.Clamp(c.B * factor, 0, 255));

    public static readonly string[] AccentPresets =
        ["#4C8DFF", "#10A37F", "#8B5CF6", "#EC4899", "#F59E0B", "#EF4444", "#06B6D4", "#64748B"];
}
