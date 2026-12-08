using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FlashTrans.Interop;

namespace FlashTrans.Views;

/// <summary>划词后出现的小图标，点一下才翻译，避免误触与提前复制。</summary>
public sealed class SelectionIcon : Window
{
    readonly DispatcherTimer _autoHide;
    readonly DispatcherTimer _hardLimit;
    IntPtr _hwnd;
    string _text = "";
    IntPtr _deferredTarget;
    Point _anchor;

    public Action<string>? Clicked;
    public Action<IntPtr, Point>? DeferredClicked;

    public SelectionIcon()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        Width = 30;
        Height = 26;
        Focusable = false;
        ShowActivated = false;

        var badge = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 10, ShadowDepth = 2, Opacity = 0.45, Color = Colors.Black
            },
            Child = UiKit.Icon(UiKit.IconGlobe, 15),
        };
        badge.SetResourceReference(Border.BackgroundProperty, "BgCard");
        badge.SetResourceReference(Border.BorderBrushProperty, "Accent");
        badge.MouseLeftButtonUp += (_, _) =>
        {
            var text = _text;
            var deferredTarget = _deferredTarget;
            var anchor = _anchor;
            HideIcon();
            if (!string.IsNullOrEmpty(text)) Clicked?.Invoke(text);
            else if (deferredTarget != IntPtr.Zero) DeferredClicked?.Invoke(deferredTarget, anchor);
        };
        // 悬停时暂停自动隐藏，但有硬上限兜底：划词后光标常常正好压在图标上，
        // 只靠 MouseLeave 会让它一直留在屏幕上赶不走。
        badge.MouseEnter += (_, _) => _autoHide!.Stop();
        badge.MouseLeave += (_, _) => { _autoHide!.Stop(); _autoHide.Start(); };
        // 右键就地赶走，不用等超时
        badge.MouseRightButtonUp += (_, e) => { e.Handled = true; HideIcon(); };

        Content = badge;

        _autoHide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _autoHide.Tick += (_, _) => HideIcon();

        _hardLimit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _hardLimit.Tick += (_, _) => HideIcon();

        Deactivated += (_, _) => HideIcon();
        SourceInitialized += (_, _) => MakeToolWindow();
    }

    void MakeToolWindow()
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = Win32.GetWindowLong(_hwnd, Win32.GWL_EXSTYLE);
        Win32.SetWindowLong(_hwnd, Win32.GWL_EXSTYLE, ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE);
    }

    public bool IsHitByScreenPoint(POINT pt)
    {
        if (!IsVisible || _hwnd == IntPtr.Zero) return false;
        var hit = Win32.WindowFromPoint(pt);
        if (hit == IntPtr.Zero) return false;
        return hit == _hwnd || Win32.GetAncestor(hit, Win32.GA_ROOT) == _hwnd;
    }

    public void ShowAt(Point anchor, string text)
    {
        _text = text;
        _deferredTarget = IntPtr.Zero;
        _anchor = anchor;
        ShowNear(anchor);
    }

    /// <summary>延后取词模式：先只显示图标，不发 Ctrl+C；仅在用户真正点击时才向目标窗口取词。</summary>
    public void ShowDeferredAt(Point anchor, IntPtr targetWindow)
    {
        _text = "";
        _deferredTarget = targetWindow;
        _anchor = anchor;
        ShowNear(anchor);
    }

    void ShowNear(Point anchor)
    {
        var work = ScreenHelper.WorkAreaAt(ScreenHelper.CursorPos(), this);
        var (left, top) = ScreenHelper.PlaceNear(anchor, Width, Height, work, gap: 8);
        Left = left;
        Top = top;

        if (!IsVisible) Show();
        _autoHide.Stop();
        _autoHide.Start();
        _hardLimit.Stop();
        _hardLimit.Start();
    }

    public void HideIcon()
    {
        _autoHide.Stop();
        _hardLimit.Stop();
        _text = "";
        _deferredTarget = IntPtr.Zero;
        if (IsVisible) Hide();
    }
}
