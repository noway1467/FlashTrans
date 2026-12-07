using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using FlashTrans.Interop;
using FlashTrans.Services;

namespace FlashTrans.Views;

/// <summary>
/// 录制中的小浮条：一个闪的红点、录了多久、多少帧，以及怎么停。
///
/// 跟 LongShotHud 一样摆在选区外面——摆里面会被录进去，
/// 而且这条东西上的秒数每帧都在变，录出来满屏都是它在跳。
/// 别指望 WDA_EXCLUDEFROMCAPTURE 兜底，见 <see cref="Win32.WDA_EXCLUDEFROMCAPTURE"/>：
/// 对本项目这种 BitBlt 抓屏，隐身的窗口在片子里是一块纯黑，比录到浮条还糟。
/// </summary>
public sealed class RecordHud : Window
{
    /// <summary>
    /// 暂停/继续的热键。走 RegisterHotKey 而不是轮询按键状态：注册过的热键会被系统
    /// 吃掉，不会漏进正在录的那个程序里——轮询的话按一次暂停，被录的编辑器里也多了个 p。
    /// </summary>
    public const string PauseHotkey = "Ctrl+Alt+P";

    /// <summary>
    /// 取消并丢弃的热键。Esc 是「停下来保存」，这个是「不要了」。
    /// 选 C 是因为 Ctrl+Alt 下 Q/W/E/S/H/P 都被占了（见 Settings 里那几个 Hk*）。
    /// </summary>
    public const string CancelHotkey = "Ctrl+Alt+C";

    const int PauseHotkeyId = 0xA1F0;
    const int CancelHotkeyId = 0xA1F1;

    readonly TextBlock _text;
    readonly TextBlock _hint;
    readonly TextBlock _pauseLabel;
    readonly TextBlock _muteLabel;
    readonly Border _muteButton;
    readonly Border _pauseButton;
    readonly Border _stopButton;
    readonly Ellipse _dot;
    readonly RECT _region;
    readonly int _maxSeconds;
    readonly bool _captureAudio;
    int _ticks;
    /// <summary>Esc 已经松开过一次了，从现在起按下才算「停」。见轮询那段。</summary>
    bool _escArmed;
    /// <summary>热键没注册上时的兜底轮询用：上一拍那个组合键是不是按着的。</summary>
    bool _pauseChordDown;
    bool _cancelChordDown;
    bool _hotkeyOk;
    bool _cancelHotkeyOk;
    bool _encoding;
    int _lastFrames;
    TimeSpan _lastElapsed;
    double _lastUiReportMs = -1;
    bool _manuallyPlaced;
    bool _placing;
    IntPtr _hwnd;

    /// <summary>用户按过 Esc 或者点了停止按钮。录制那边每帧问一次。</summary>
    public bool Stopped { get; private set; }

    /// <summary>
    /// 用户要取消：录到的东西不要了。跟 Stopped 分开两个标志，因为两者的收尾完全不同
    /// ——那个要编码保存，这个要把临时帧和半成品都删掉。
    /// 录制阶段和编码阶段都可能被置上。
    /// </summary>
    public bool Cancelled { get; private set; }

    /// <summary>
    /// 用户按了取消。录制阶段靠轮询 <see cref="Cancelled"/> 就够了（每帧问一次），
    /// 但编码阶段没有那个循环，所以这儿给个事件，让调用方能立刻去掐编码。
    /// 在界面线程上触发。
    /// </summary>
    public event Action? CancelRequested;

    /// <summary>正暂停着。录制那边每拍问一次，为 true 就不抓帧、也不走时钟。</summary>
    public bool Paused { get; private set; }

    /// <summary>用户按了静音按钮，当前是否静音。</summary>
    public bool Muted { get; private set; }

    public RecordHud(RECT region, int maxSeconds, bool captureAudio)
    {
        _region = region;
        _maxSeconds = maxSeconds;
        _captureAudio = captureAudio;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        // 不能抢焦点：录的是别人的窗口，一抢它就失去激活态，标题栏变灰、
        // 光标不闪了，录出来的画面跟用户平时看到的不一样。
        ShowActivated = false;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        _dot = new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        _text = new TextBlock
        {
            Name = "RecordStatus",
            Text = $"录制中… 0.0s / {maxSeconds}s",
            // 秒数、帧数和暂停文案变化时，操作按钮不能在鼠标下方来回移动。
            Width = 240,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEC)),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
        };

        _pauseLabel = new TextBlock
        {
            Text = "暂停",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEC)),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
        };

        // 自己拿 Border 拼一个按钮：Button 的默认模板在 AllowsTransparency 的窗口上
        // 会带一层灰底，而且点它要抢焦点。
        _pauseButton = new Border
        {
            Name = "RecordPause",
            MinHeight = 28,
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2, 8, 3),
            Margin = new Thickness(10, 0, 0, 0),
            Cursor = Cursors.Hand,
            Child = _pauseLabel,
            ToolTip = $"暂停 / 继续（{PauseHotkey}）",
        };
        _pauseButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            TogglePause();
        };

        _muteLabel = new TextBlock
        {
            Text = _captureAudio ? "🔊" : "🔇",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEC)),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Segoe UI Emoji"),
        };

        _muteButton = new Border
        {
            Name = "RecordMute",
            MinHeight = 28,
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2, 8, 3),
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.Hand,
            Child = _muteLabel,
            ToolTip = "静音 / 取消静音",
            Visibility = AudioCapture.IsAvailable && _captureAudio ? Visibility.Visible : Visibility.Collapsed,
        };
        _muteButton.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleMute();
        };

        // 取消：红底红字，跟旁边那两个中性色的按钮拉开距离。
        // 按下去录到的东西就没了，不能让它看起来跟「暂停」是一类操作。
        var cancelLabel = new TextBlock
        {
            Text = "取消",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9A, 0x92)),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
        };
        var cancel = new Border
        {
            Name = "RecordCancel",
            MinHeight = 28,
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0x3B, 0x30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0x3B, 0x30)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2, 8, 3),
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.Hand,
            Child = cancelLabel,
            ToolTip = $"取消，不保存（{CancelHotkey}）",
        };
        cancel.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Cancel();
        };

        _stopButton = new Border
        {
            Name = "RecordStop",
            MinHeight = 28,
            Background = new SolidColorBrush(Color.FromArgb(0x55, 0x4C, 0x8D, 0xFF)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2, 8, 3),
            Margin = new Thickness(6, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "停止录制并保存文件（Esc）",
            Child = new TextBlock
            {
                Text = "停止并保存", FontSize = 11.5, Foreground = _text.Foreground,
                VerticalAlignment = VerticalAlignment.Center, FontFamily = _text.FontFamily,
            },
        };
        _stopButton.MouseLeftButtonUp += (_, e) => { e.Handled = true; Stop(); };

        var gripVisual = new FrameworkElementFactory(typeof(TextBlock));
        gripVisual.SetValue(TextBlock.TextProperty, "⠿");
        gripVisual.SetValue(TextBlock.FontSizeProperty, 20d);
        gripVisual.SetValue(TextBlock.ForegroundProperty, _text.Foreground);
        gripVisual.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        var grip = new Thumb
        {
            Name = "RecordDrag", Width = 22, Height = 28, Cursor = Cursors.SizeAll,
            Focusable = false, ToolTip = "拖动调整工具栏位置",
            Template = new ControlTemplate(typeof(Thumb)) { VisualTree = gripVisual },
        };
        grip.DragDelta += (_, e) =>
        {
            _manuallyPlaced = true;
            MoveTo(new Point(Left + e.HorizontalChange, Top + e.VerticalChange));
        };

        _hint = new TextBlock
        {
            Text = "Esc 停止",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xAA)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            FontFamily = new FontFamily("Microsoft YaHei UI"),
        };

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(grip);
        row.Children.Add(_dot);
        row.Children.Add(_text);
        row.Children.Add(_pauseButton);
        row.Children.Add(_muteButton);
        row.Children.Add(_stopButton);
        row.Children.Add(cancel);
        row.Children.Add(_hint);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x19, 0x1C, 0x23)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 5, 11, 5),
            Child = row,
            SnapsToDevicePixels = true,
        };

        // 自己不接键盘（没焦点），只能盯着 Esc 的实时状态。顺便让红点闪起来。
        var poll = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(60),
        };
        poll.Tick += (_, _) =>
        {
            WatchEsc((Win32.GetAsyncKeyState(Win32.VK_ESCAPE) & 0x8000) != 0);

            // 热键被别的程序占了才走这条：轮询组合键，只在「刚按下」那一拍翻转，
            // 不然按住 200ms 就来回切好几次。代价是这个 p 会漏进被录的程序里。
            if (!_hotkeyOk) WatchPauseChord(ChordDown());
            if (!_cancelHotkeyOk) WatchCancelChord(CancelChordDown());

            // 每 8 拍（约 500ms）翻一次，让人一眼看出还在录。
            // 暂停时不闪：停着的红点 + 「已暂停」才是「真的停住了」的样子。
            if (++_ticks % 8 == 0)
            {
                if (!Paused && !_encoding && !Cancelled)
                    _dot.Opacity = _dot.Opacity > 0.5 ? 0.25 : 1.0;
                // 新出现的置顶窗口可能盖住浮条；恢复层级时不切走正在录制的窗口焦点。
                KeepAbove();
            }
        };
        poll.Start();
        Closed += (_, _) => poll.Stop();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            _hwnd = hwnd;
            var ex = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
            // NOACTIVATE：点它也不抢焦点。TOOLWINDOW：不进任务栏，也不被当成可截的窗口。
            Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE,
                ex | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE);

            // 热键注册在这个浮条自己的 HWND 上，随窗口一起消失，不用管全局那份。
            var spec = HotkeySpec.Parse(PauseHotkey);
            if (!spec.IsEmpty)
                _hotkeyOk = Win32.RegisterHotKey(
                    hwnd, PauseHotkeyId, spec.Win32Modifiers, spec.VirtualKey);
            if (!_hotkeyOk)
                Log.Warn($"录制暂停热键 {PauseHotkey} 注册失败，改用轮询");

            var cancelSpec = HotkeySpec.Parse(CancelHotkey);
            if (!cancelSpec.IsEmpty)
                _cancelHotkeyOk = Win32.RegisterHotKey(
                    hwnd, CancelHotkeyId, cancelSpec.Win32Modifiers, cancelSpec.VirtualKey);
            if (!_cancelHotkeyOk)
                Log.Warn($"录制取消热键 {CancelHotkey} 注册失败，改用轮询");

            // 提示条上只写真正拿到的那几个键：承诺了按不动的键，比不写还糟。
            // 两个都没拿到也还有 Esc 和浮条上的按钮，功能不缺。
            _hint.ToolTip = (_hotkeyOk, _cancelHotkeyOk) switch
            {
                (true, true) => $"{PauseHotkey} 暂停 · {CancelHotkey} 取消 · Esc 停止并保存",
                (true, false) => $"{PauseHotkey} 暂停 · Esc 停止并保存",
                (false, true) => $"{CancelHotkey} 取消 · Esc 停止并保存",
                _ => "Esc 停止并保存",
            };

            System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        };

        Closed += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (_hotkeyOk) Win32.UnregisterHotKey(hwnd, PauseHotkeyId);
            if (_cancelHotkeyOk) Win32.UnregisterHotKey(hwnd, CancelHotkeyId);
        };

        Loaded += (_, _) => Place();
        SizeChanged += (_, _) => { if (IsLoaded && !_placing) Place(); };
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0021) // WM_MOUSEACTIVATE：拖动和点击都保留录制目标的焦点。
        {
            handled = true;
            return new IntPtr(3); // MA_NOACTIVATE
        }
        if (msg != Win32.WM_HOTKEY) return IntPtr.Zero;
        switch (wParam.ToInt32())
        {
            case PauseHotkeyId:
                handled = true;
                TogglePause();
                break;
            case CancelHotkeyId:
                handled = true;
                Cancel();
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>暂停键那个组合现在按着没有。</summary>
    static bool ChordDown()
        => (Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0
        && (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0
        && (Win32.GetAsyncKeyState(0x50 /* VK_P */) & 0x8000) != 0;

    /// <summary>取消键那个组合现在按着没有。</summary>
    static bool CancelChordDown()
        => (Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0
        && (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0
        && (Win32.GetAsyncKeyState(0x43 /* VK_C */) & 0x8000) != 0;

    /// <summary>只在「上一拍没按、这一拍按下」时翻转。拎出来是为了能测。</summary>
    internal void WatchPauseChord(bool down)
    {
        if (down && !_pauseChordDown) TogglePause();
        _pauseChordDown = down;
    }

    /// <summary>
    /// 取消键的兜底轮询。跟暂停那个一样只认「刚按下」那一拍——取消是不可逆的，
    /// 更不能因为按住 200ms 就重复触发。
    /// </summary>
    internal void WatchCancelChord(bool down)
    {
        if (down && !_cancelChordDown) Cancel();
        _cancelChordDown = down;
    }

    /// <summary>
    /// 取消：录到的东西不要了。
    ///
    /// 跟 TogglePause 不同，编码阶段照样受理——编几百帧要好几秒，
    /// 那段时间里用户最可能想反悔，也正是「只能暂停不能取消」最难受的地方。
    /// 取消完就把暂停解掉：录制循环是靠 paused 挂着的，不解开它会先卡在
    /// 暂停分支里，要多等一拍才看得见取消。
    /// </summary>
    internal void Cancel()
    {
        if (Cancelled) return;
        Cancelled = true;
        Paused = false;
        _dot.Opacity = 1.0;
        _dot.Fill = new SolidColorBrush(Color.FromRgb(0x8A, 0x90, 0x99));   // 灰：不再录了
        _text.Text = "正在取消…";
        _pauseLabel.Text = "暂停";
        _pauseButton.Visibility = Visibility.Collapsed;
        _muteButton.Visibility = Visibility.Collapsed;
        _stopButton.Visibility = Visibility.Collapsed;
        _hint.Text = "";

        // 订阅方在这儿去掐编码。放在界面都改完之后：这个回调可能同步跑挺久
        // （要等外部进程被杀掉），先把「正在取消…」画出来，屏幕上才不是一僵。
        try { CancelRequested?.Invoke(); }
        catch (Exception ex) { Log.Warn("取消录制的回调出错：" + ex.Message); }
    }

    /// <summary>暂停 / 继续。编码阶段按了不算——那时候已经没帧可录了。</summary>
    internal void TogglePause()
    {
        if (_encoding || Stopped || Cancelled) return;
        Paused = !Paused;
        _dot.Opacity = 1.0;
        _dot.Fill = new SolidColorBrush(Paused
            ? Color.FromRgb(0xFF, 0xB0, 0x2E)    // 暂停：琥珀，一眼看出不是在录
            : Color.FromRgb(0xFF, 0x3B, 0x30));
        _pauseLabel.Text = Paused ? "继续" : "暂停";
        Render();
        // 窄屏换行后仍约束可见范围；Place 会保留用户拖动后的位置。
        if (IsLoaded) Place();
    }

    /// <summary>静音 / 取消静音。只有开着音频录制时才显示这个按钮。</summary>
    internal void ToggleMute()
    {
        if (_encoding || Stopped || Cancelled || !_captureAudio) return;
        Muted = !Muted;
        _muteLabel.Text = Muted ? "🔇" : "🔊";
        _muteButton.Background = new SolidColorBrush(Muted
            ? Color.FromArgb(0x50, 0xFF, 0x3B, 0x30)    // 静音：红底提示
            : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    }

    /// <summary>
    /// Esc 的判定。要等它松开过一次才开始算：用户拿 Esc 关掉别的东西之后马上点
    /// 「录制」，或者手还搭在 Esc 上，这时候键是按下状态——直接采信的话，录制刚
    /// 开始就被判成「用户要停」，一帧都没录到，而屏幕上只剩一句「录制没成功」，
    /// 根本看不出是这个原因。
    ///
    /// 单独拎出来是为了能测：真去注入一次 Esc 的话，按键会落到当前有焦点的那个
    /// 窗口上（这个浮条自己是 NOACTIVATE，从不抢焦点），自测不能那么干。
    /// </summary>
    internal void WatchEsc(bool escDown)
    {
        // 已经取消了就别再认 Esc：那会把「不要了」翻成「停下并保存」，
        // 正好跟用户刚按的相反。
        if (Cancelled) return;
        if (!escDown) _escArmed = true;
        else if (_escArmed) Stop();
    }

    internal void Stop()
    {
        if (Cancelled || _encoding || Stopped) return;
        Stopped = true;
        Paused = false;
        _dot.Opacity = 1;
        _text.Text = "正在停止…";
        _pauseButton.Visibility = Visibility.Collapsed;
        _muteButton.Visibility = Visibility.Collapsed;
        _stopButton.Visibility = Visibility.Collapsed;
        _hint.Text = "";
    }

    public void Report(int frames, TimeSpan elapsed)
    {
        // 记下来：暂停期间没有新的 Report 进来，但文字要从「录制中」改成「已暂停」，
        // 那时候得靠这两个值把秒数和帧数原样留在屏幕上。
        _lastFrames = frames;
        _lastElapsed = elapsed;
        if (_lastUiReportMs >= 0 && elapsed.TotalMilliseconds - _lastUiReportMs < 100)
            return;
        _lastUiReportMs = elapsed.TotalMilliseconds;
        Render();
    }

    void Render()
    {
        // 取消之后那行字就定在「正在取消…」：这时候还可能有在途的 Report 进来，
        // 让它把字改回「录制中…」的话，屏幕上看着像没取消掉。
        if (_encoding || Cancelled || Stopped) return;
        var head = Paused ? "已暂停" : "录制中…";
        _text.Text = $"{head} {_lastElapsed.TotalSeconds:0.0}s / {_maxSeconds}s（{_lastFrames} 帧）";
    }

    /// <summary>编码可能要几秒，把浮条留着改个说法，别让屏幕上什么反馈都没有。</summary>
    public void ReportEncoding(int frames)
    {
        _encoding = true;
        if (Cancelled) return;   // 取消了就别再改字，让「正在取消…」留着
        _dot.Opacity = 1.0;
        _dot.Fill = new SolidColorBrush(Color.FromRgb(0x4C, 0x8D, 0xFF));
        _text.Text = $"正在编码 {frames} 帧…";
        _pauseLabel.Text = "暂停";
        // 编码阶段暂停没意义，但取消有——这时候取消按钮要留着。
        _pauseButton.Visibility = Visibility.Collapsed;
        _muteButton.Visibility = Visibility.Collapsed;
        _stopButton.Visibility = Visibility.Collapsed;
        _hint.Text = _cancelHotkeyOk ? $"{CancelHotkey} 取消" : "";
    }

    /// <summary>
    /// 优先紧贴选区上方；拖动后保留用户的位置，尺寸改变时仍保证按钮留在屏幕内。
    /// </summary>
    void Place()
    {
        _placing = true;
        try
        {
            var monitor = ScreenHelper.MonitorAt(new POINT { X = _region.Left, Y = _region.Top }, this);
            MaxWidth = Math.Max(1, monitor.Width - 16);
            UpdateLayout();
            MoveTo(_manuallyPlaced ? new Point(Left, Top) : null);
            KeepAbove();
        }
        finally { _placing = false; }
    }

    void KeepAbove()
    {
        if (_hwnd != IntPtr.Zero && IsVisible)
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    void MoveTo(Point? preferred)
    {
        var tl = ScreenHelper.ToDip(new POINT { X = _region.Left, Y = _region.Top }, this);
        var br = ScreenHelper.ToDip(new POINT { X = _region.Right, Y = _region.Bottom }, this);
        var monitor = ScreenHelper.MonitorAt(new POINT { X = _region.Left, Y = _region.Top }, this);
        var position = Position(new Rect(tl, br), monitor, ActualWidth, ActualHeight, preferred);
        Left = position.X;
        Top = position.Y;
    }

    internal static Point Position(Rect selection, Rect monitor, double width, double height, Point? preferred = null)
    {
        var x = Math.Clamp(preferred?.X ?? selection.Left + (selection.Width - width) / 2,
            monitor.Left, Math.Max(monitor.Left, monitor.Right - width));
        var y = Math.Clamp(preferred?.Y ?? selection.Top - height - 8,
            monitor.Top, Math.Max(monitor.Top, monitor.Bottom - height));
        var candidates = new[]
        {
            new Point(x, y),
            new Point(x, selection.Top - height - 8),
            new Point(x, selection.Bottom + 8),
            new Point(selection.Right + 8, y),
            new Point(selection.Left - width - 8, y),
            new Point(x, monitor.Top),
            new Point(x, monitor.Bottom - height),
            new Point(monitor.Left, y),
            new Point(monitor.Right - width, y),
        };
        // 拖动到选区里时吸附到最近的外侧，避免把工具栏录进画面。
        var ordered = preferred is null ? candidates.AsEnumerable()
            : candidates.OrderBy(p => (p - new Point(x, y)).LengthSquared);
        foreach (var candidate in ordered)
        {
            var box = new Rect(candidate.X, candidate.Y, width, height);
            var overlap = Rect.Intersect(box, selection);
            if (monitor.Contains(box) && (overlap.IsEmpty || overlap.Width * overlap.Height == 0))
                return candidate;
        }
        // 满屏确实没有选区外空间时，保留可见且可操作的位置。
        return new Point(x, y);
    }
}
