using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;

namespace FlashTrans.Views;

/// <summary>
/// 截图的结果：用户按了哪个动作，以及那块图。
/// Region 是选区在屏幕物理像素里的位置，长截图要拿它去接着往下滚。
/// </summary>
public sealed record CaptureOutcome(CaptureAction Action, CapturedImage? Image, RECT Region)
{
    public static readonly CaptureOutcome Cancelled = new(CaptureAction.None, null, default);
    /// <summary>用户点了长截图，还没真正截完——宿主要接着走滚动拼接那条路。</summary>
    public bool WantsLongShot { get; init; }
    /// <summary>用户点了录制，宿主要接着在这块区域上录动图。</summary>
    public bool WantsRecord { get; init; }
}

/// <summary>
/// 截图。先把整个虚拟桌面抓成一张静态图铺满屏幕，再让用户在这张图上框选、
/// 画标注，最后从工具条挑一个动作（复制、保存、识别、识别并翻译、长截图）。
///
/// 抓成静态图有三个好处：蒙层自己不会被拍进去；屏幕上的动画不会在拖动过程中变；
/// 选区坐标直接落在图的像素上，多显示器不同 DPI 也不用换算。
/// </summary>
public sealed partial class CaptureOverlay : Window
{
    readonly CapturedImage _shot;
    readonly RECT _screen;
    readonly CaptureSelectionLayer _layer;
    readonly Canvas _canvas = new();
    readonly Border _toolbar;
    TextBox? _textBox;
    CaptureOutcome _result = CaptureOutcome.Cancelled;
    readonly DispatcherTimer _activationTimer;
    long _activationStartedAt;
    long _activeSince;
    bool _activationSettled;
    int _activationAttempts;
    string? _activationError;
    bool _closing;

    /// <summary>
    /// 走一遍截图。返回用户选了哪个动作和那块图；取消返回 Action=None。
    /// 这个调用会一直阻塞到用户做完。
    /// </summary>
    public static CaptureOutcome Pick()
    {
        var screen = ScreenCapture.VirtualScreen();
        var shot = ScreenCapture.Grab(screen);
        if (shot is null) throw new InvalidOperationException("无法读取当前屏幕，请退出受保护的桌面或全屏模式后重试截图。");

        // 蒙层激活会改变 Z 序，还会让菜单和浮窗消失。窗口边界和底图一起定格。
        var windows = TopLevelWindows(screen);
        var win = new CaptureOverlay(shot, screen);
        win._layer.WindowBounds = windows;
        // 自己起一个消息帧当模态用。不走 ShowDialog：那会禁掉本线程所有窗口，
        // 必须在 Show 前接上 Closed；首次激活就关闭时也能结束，释放宿主的截图忙标志。
        var frame = new DispatcherFrame();
        win.Closed += (_, _) => frame.Continue = false;
        try
        {
            win.Show();
            if (!win._closing) win.PlaceOverVirtualScreen();
            if (!win._closing)
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                Win32.ForceForegroundWindow(hwnd);
            }
            if (!win._closing) win.Activate();
            if (!win._closing) win.Focus();
            if (!win._closing) Dispatcher.PushFrame(frame);
            if (win._activationError is { } error) throw new InvalidOperationException(error);
            return win._result;
        }
        finally { win.CloseOnce(); }
    }

    internal CaptureOverlay(CapturedImage shot, RECT screen,
        Func<CapturedImage, CancellationToken, Task<IReadOnlyList<OcrTextRegion>>>? recognizeRegions = null)
    {
        var language = S.OcrLang;
        var engine = S.OcrEngine;
        _recognizeRegions = recognizeRegions
            ?? ((image, ct) => OcrService.RecognizeRegionsAsync(image, language, ct, engine));
        _shot = shot;
        _screen = screen;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;

        _layer = new CaptureSelectionLayer(shot)
        {
            PenColor = ParseColor(S.CapturePenColor),
            PenWidth = CaptureLimits.ClampPenWidth(S.CapturePenWidth),
            TextSize = CaptureLimits.ClampFontSize(S.CaptureFontSize),
            TextBold = S.CaptureFontBold,
            TextItalic = S.CaptureFontItalic,
            MosaicBlock = CaptureLimits.ClampMosaicBlock(S.CaptureMosaicBlock),
        };
        _layer.Cancelled += Close;
        _layer.Committed += () => Finish(S.CaptureEnterAction);
        _layer.SelectionChanged += OnSelectionChanged;
        _layer.SizeChanged += (_, _) => _layer.PreviewWindow(Mouse.GetPosition(_layer));
        _layer.TextRequested += StartTextInput;
        // 点中一段文字时第二行要换成字号那一排——没选工具时也得能改刚写的字
        _layer.ActiveChanged += SyncToolbar;

        _toolbar = BuildToolbar();
        _toolbar.Visibility = Visibility.Collapsed;
        // 参数行和状态文字的尺寸在 WPF 布局完成后才确定，避免沿用展开前的高度。
        _toolbar.SizeChanged += (_, _) => PlaceToolbar();

        _canvas.Children.Add(_layer);
        _canvas.Children.Add(_toolbar);
        Content = _canvas;
        InitializeRedaction();
        InitializeColorPicker();

        // 层要铺满整个画布。Canvas 不会自己撑孩子，得跟着尺寸走。
        _canvas.SizeChanged += (_, _) =>
        {
            _layer.Width = _canvas.ActualWidth;
            _layer.Height = _canvas.ActualHeight;
            PlaceToolbar();
        };

        PreviewKeyDown += OnKey;
        // 原生菜单/置顶软件会在首次激活时恢复自己的焦点。给启动阶段短暂的恢复机会，
        // 连续稳定 240ms 后再恢复「切走即关闭」，避免无限抢焦点。
        _activationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _activationTimer.Tick += (_, _) => SettleActivation();
        Loaded += (_, _) =>
        {
            if (_closing || !ShowActivated) return;
            _activationStartedAt = Environment.TickCount64;
            _activationTimer.Start();
        };
        Activated += (_, _) => _activeSince = Environment.TickCount64;
        Deactivated += (_, _) =>
        {
            _activeSince = 0;
            if (_activationSettled) CloseOnce();
        };
        Closing += (_, _) => { _closing = true; _activationTimer.Stop(); CancelRedaction(); };
        Closed += (_, _) =>
        {
            _layer.ReleaseResources();
            Content = null;
        };
    }

    void SettleActivation()
    {
        if (_closing) { _activationTimer.Stop(); return; }
        var now = Environment.TickCount64;
        if (IsActive)
        {
            if (now - _activeSince < 240) return;
            _activationSettled = true;
            _activationTimer.Stop();
            return;
        }
        if (++_activationAttempts > 3 || now - _activationStartedAt >= 1000)
        {
            _activationError = "截图窗口未能获得焦点，请关闭目标软件的全屏/置顶模式后重试。"
                + "若目标软件以管理员权限运行，请以管理员身份重新启动闪译。";
            CloseOnce();
            return;
        }
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOACTIVATE);
        Win32.ForceForegroundWindow(hwnd);
        if (!_closing) Activate();
        if (!_closing) Focus();
    }

    /// <summary>
    /// 关窗口，但只关一次。
    ///
    /// 自己 Close 的过程中焦点会被交出去，那会再触发一次 Deactivated；
    /// 上面那个处理器又调 Close，WPF 就在 VerifyNotClosing 里抛
    /// 「Cannot ... Close ... while a Window is closing」。这异常从 WndProc 里冒出来，
    /// 栈里一帧本程序的代码都没有，光看日志根本看不出是谁干的。
    /// </summary>
    void CloseOnce()
    {
        if (_closing) return;
        _closing = true;
        Close();
    }

    static AppSettings S => SettingsService.Instance.Current;

    // ------------------------------------------------------------- 结束

    /// <summary>按某个动作收尾。导出失败（没选区）就什么都不做，让用户继续。</summary>
    void Finish(CaptureAction action)
    {
        if (action == CaptureAction.None) { CloseOnce(); return; }
        if (!_layer.HasSelection) return;

        RefreshRedactionSelection();
        if (!CanExportRedaction()) return;
        CommitTextInput();

        var img = _layer.Export();
        if (img is null) return;

        _result = new CaptureOutcome(action, img, SelectionInScreen());
        CloseOnce();
    }

    /// <summary>选区换算到屏幕物理像素。长截图要在这块区域上接着滚。</summary>
    RECT SelectionInScreen()
    {
        var bounds = _layer.SelectionPixels;
        return new RECT
        {
            Left = _screen.Left + bounds.Left,
            Top = _screen.Top + bounds.Top,
            Right = _screen.Left + bounds.Right,
            Bottom = _screen.Top + bounds.Bottom,
        };
    }

    /// <summary>长截图：不在这儿截，把选区交出去让宿主慢慢滚。</summary>
    void FinishLongShot()
    {
        if (!_layer.HasSelection) return;
        if (!CanLeaveRedaction()) return;
        _result = new CaptureOutcome(CaptureAction.None, null, SelectionInScreen()) { WantsLongShot = true };
        CloseOnce();
    }

    /// <summary>
    /// 录制：同样把选区交出去，由宿主在真实屏幕上录。
    ///
    /// 画过的标注不会进动图——录的是蒙层关掉之后的实时画面，
    /// 而标注是画在那张定格图上的。这是应该的：录像要的是接下来发生的事，
    /// 不是刚才那一瞬间。
    /// </summary>
    void FinishRecord()
    {
        if (!_layer.HasSelection) return;
        if (!CanLeaveRedaction()) return;
        _result = new CaptureOutcome(CaptureAction.None, null, SelectionInScreen()) { WantsRecord = true };
        CloseOnce();
    }

    // ------------------------------------------------------------- 坐标

    /// <summary>
    /// 按物理像素摆到整个虚拟桌面上。不用 Left/Top/Width/Height：那些是 DIP，
    /// 多显示器不同缩放时窗口会对不上边。
    /// </summary>
    void PlaceOverVirtualScreen()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, _screen.Left, _screen.Top,
            _screen.Right - _screen.Left, _screen.Bottom - _screen.Top,
            Win32.SWP_SHOWWINDOW);
    }

    /// <summary>从大图里裁一块。越界自动收进去。</summary>
    internal static CapturedImage? CropPixels(CapturedImage src, int x, int y, int w, int h)
    {
        x = Math.Clamp(x, 0, Math.Max(0, src.Width - 1));
        y = Math.Clamp(y, 0, Math.Max(0, src.Height - 1));
        w = Math.Min(w, src.Width - x);
        h = Math.Min(h, src.Height - y);
        if (w <= 0 || h <= 0) return null;

        var dst = GC.AllocateUninitializedArray<byte>(w * 4 * h);
        for (var row = 0; row < h; row++)
            Array.Copy(src.Pixels, (y + row) * src.Stride + x * 4, dst, row * w * 4, w * 4);
        return new CapturedImage(w, h, dst);
    }

    /// <summary>
    /// 单独造一层选区来渲染，不弹窗、不接鼠标——给自测截图用。
    /// 这层蒙层平时盖满整个屏幕，只能靠渲染成图才看得出压暗深浅、提示字大小、
    /// 尺寸标签摆没摆对，断言一个都测不到。
    /// selection 传 null 就是刚弹出来还没拖的样子。
    /// </summary>
    internal static FrameworkElement LayerForShot(CapturedImage shot, Size size, Rect? selection,
                                                  CaptureTool tool = CaptureTool.None,
                                                  Action<CaptureSelectionLayer>? draw = null)
    {
        var layer = new CaptureSelectionLayer(shot) { Tool = tool };
        layer.Measure(size);
        layer.Arrange(new Rect(size));
        if (selection is { } sel) layer.PresetSelection(sel);
        draw?.Invoke(layer);
        layer.UpdateLayout();
        return layer;
    }

    static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0xFF, 0x3B, 0x30); }
    }
}
