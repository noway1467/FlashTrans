using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using FlashTrans.Views;

namespace FlashTrans;

/// <summary>全局协调者：消息窗口、托盘、热键、划词、窗口生命周期。</summary>
public sealed partial class AppHost : IDisposable
{
    MessageWindow _msg = null!;
    TrayIcon _tray = null!;
    HotkeyManager _hotkeys = null!;
    readonly MouseSelectionHook _mouseHook = new();
    readonly DoubleCtrlHook _ctrlHook = new();

    MainWindow? _main;
    PopupWindow? _popup;
    InputTranslateBar? _inputBar;
    SelectionIcon? _icon;
    SettingsWindow? _settings;
    QuickLaunchWindow? _quickLaunch;
    readonly Dictionary<string, DesktopShelfWindow> _desktopShelves = new(StringComparer.Ordinal);
    DispatcherOperation? _shelfShowOperation;

    uint _lastClipSeq;
    bool _clipboardHooked;
    bool _diagnosticMode;
    CancellationTokenSource? _selectionCts;
    DispatcherTimer? _preloadTimer;
    DispatcherTimer? _updateTimer;
    (bool Enabled, bool Administrator)? _startupChoice;

    static AppSettings S => SettingsService.Instance.Current;

    public void Start(bool startHidden, bool diagnostic = false)
    {
        _diagnosticMode = diagnostic;
        if (!diagnostic) StartupService.ChangeCompleted += SyncStartup;
        _msg = new MessageWindow("FlashTrans.Messages");
        _msg.Message += OnMessage;

        _tray = new TrayIcon(_msg.Handle, TrayTip());
        _tray.LeftClick += () => ToggleMainWindow();
        _tray.DoubleClick += () => ShowMainWindow(focusInput: true);
        _tray.RightClick += ShowTrayMenu;

        _hotkeys = new HotkeyManager(_msg.Handle);
        _hotkeys.Triggered += OnHotkey;
        if (!diagnostic)
        {
            _hotkeys.Rebind(S);
            ReportHotkeyFailures();
        }

        SettingsService.Instance.Changed += OnSettingsChanged;
        if (!diagnostic) ApplyInputHooks(S);

        if (!startHidden) ShowMainWindow(focusInput: true);
        if (!diagnostic)
        {
            WarmupWhenIdle();
            SyncStartupWhenIdle();
            CheckUpdatesWhenIdle();
        }
        PreloadWhenIdle(startHidden, preloadOcr: !diagnostic);
        ScheduleDesktopShelf();
    }

    // ------------------------------------------------------------- 消息分发

    bool OnMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_HOTKEY:
                return _hotkeys.Handle(wParam);
            case Win32.WM_TRAY:
                _tray.Handle(lParam);
                return true;
            case Win32.WM_CLIPBOARDUPDATE:
                OnClipboardUpdate();
                return true;
            case Win32.WM_POWERBROADCAST when wParam.ToInt32() is Win32.PBT_APMRESUMEAUTOMATIC or Win32.PBT_APMRESUMESUSPEND:
            case Win32.WM_DISPLAYCHANGE:
                if (!_diagnosticMode) RefreshInputHooks();
                return false;
            case Win32.WM_SETTINGCHANGE:
                if (S.Theme == AppTheme.System && IsSystemThemeBroadcast(lParam))
                    ThemeService.RefreshIfFollowingSystem(S);
                return false;
        }
        return false;
    }

    static bool IsSystemThemeBroadcast(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero) return true;
        var area = System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam);
        return string.Equals(area, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase);
    }

    void RefreshInputHooks()
    {
        try
        {
            _hotkeys?.RefreshCaptureHook();
            _mouseHook.Refresh();
            _ctrlHook.Refresh();
        }
        catch (Exception ex) { Log.Warn("恢复输入钩子失败：" + ex.Message); }
    }

    void OnHotkey(HotkeyAction action)
    {
        // RegisterHotKey 会把已注册组合发成 WM_HOTKEY，而非普通按键。
        // 设置页正在录键时仍走校验，不能顺手把截图/启动面板等功能触发出来。
        if (_hotkeys?.GetBinding(action) is { } spec && _settings?.TryRecordHotkey(spec) == true) return;
        switch (action)
        {
            case HotkeyAction.TranslateSelection:
                _ = TranslateSelectionAsync(fromHotkey: true);
                break;
            case HotkeyAction.InputTranslate:
                _ = StartInputTranslateAsync();
                break;
            case HotkeyAction.ToggleWindow:
                ToggleMainWindow();
                break;
            case HotkeyAction.TranslateClipboard:
                var text = SelectionReader.ReadText();
                if (!string.IsNullOrWhiteSpace(text)) ShowPopupFor(text!, null);
                else Toast("剪贴板里没有文本");
                break;
            case HotkeyAction.ToggleSelection:
                ToggleSelectionMode();
                break;
            case HotkeyAction.NextProvider:
                ShowMainWindow(focusInput: false);
                _main?.SelectNextProvider();
                break;
            case HotkeyAction.CaptureOcr:
                _ = CaptureAsync();
                break;
            case HotkeyAction.TogglePopup:
                TogglePopupWindow();
                break;
            case HotkeyAction.QuickLaunch:
                ToggleQuickLaunch();
                break;
        }
    }

    // ------------------------------------------------------------- 划词

    void ApplyInputHooks(AppSettings s)
    {
        _mouseHook.RequiredModifier = s.SelectionModifier;
        _mouseHook.ShouldIgnore = () => (s.SkipOwnWindow && IsOwnWindowActive()) || ApplicationExclusions.ForegroundExcluded;

        if (s.SelectionMode == SelectionMode.Off)
        {
            _mouseHook.Stop();
            _mouseHook.SelectionMade -= OnSelectionMade;
            _mouseHook.PointerDown -= OnPointerDown;
            HideSelectionIcon();   // 关掉时把已经弹出来的图标一起收走
        }
        else if (!_mouseHook.IsRunning)
        {
            _mouseHook.SelectionMade -= OnSelectionMade;
            _mouseHook.SelectionMade += OnSelectionMade;
            _mouseHook.PointerDown -= OnPointerDown;
            _mouseHook.PointerDown += OnPointerDown;
            _mouseHook.Start();
        }

        if (s.DoubleCtrlWake)
        {
            if (!_ctrlHook.IsRunning)
            {
                _ctrlHook.Triggered -= OnDoubleCtrl;
                _ctrlHook.Triggered += OnDoubleCtrl;
                _ctrlHook.Start();
            }
        }
        else
        {
            _ctrlHook.Stop();
            _ctrlHook.Triggered -= OnDoubleCtrl;
        }

        HookClipboard(s.MonitorClipboard);
    }

    void OnDoubleCtrl() => Application.Current?.Dispatcher.BeginInvoke(
        () => _ = TranslateSelectionAsync(fromHotkey: true), DispatcherPriority.Normal);

    void OnPointerDown(POINT pt)
    {
        if (_icon is not { IsVisible: true }) return;
        Application.Current?.Dispatcher.BeginInvoke(() => DismissSelectionIconIfOutside(pt),
            DispatcherPriority.Input);
    }

    void OnSelectionMade(MouseSelectionEvent ev)
    {
        // 钩子线程回到界面线程
        Application.Current?.Dispatcher.BeginInvoke(() => _ = HandleSelectionAsync(ev),
            DispatcherPriority.Background);
    }

    async Task HandleSelectionAsync(MouseSelectionEvent ev)
    {
        var mode = S.SelectionMode;
        if (mode == SelectionMode.Off || ApplicationExclusions.ForegroundExcluded) return;

        _selectionCts?.Cancel();
        var cts = new CancellationTokenSource();
        _selectionCts = cts;

        try
        {
            await Task.Delay(60, cts.Token);   // 等目标程序把选区确定下来
            if (cts.IsCancellationRequested) return;

            var fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero || (ev.TargetWindow != IntPtr.Zero && fg != ev.TargetWindow)) return;
            if (S.SkipOwnWindow && IsOwnWindowActive()) return;
            if (ApplicationExclusions.IsExcluded(fg)) return;
            if (!MouseSelectionHook.IsClientAreaHit(fg, ev.DownPoint)) return;

            // 1) 优先通过 UI Automation 无感取词：不发 Ctrl+C、不碰剪贴板
            var uia = await UiSelectionReader.TryGetSelectedTextAsync(
                fg, ev.DownPoint, ev.Point, S.MaxSelectionChars, cts.Token);
            if (cts.IsCancellationRequested) return;

            var anchor = ScreenHelper.ToDip(ev.Point, _popup);

            if (uia.Status == UiSelectionStatus.Found && !string.IsNullOrWhiteSpace(uia.Text))
            {
                var text = uia.Text!;
                if (text.Length > S.MaxSelectionChars) return;
                if (mode == SelectionMode.Direct) ShowPopupFor(text, anchor);
                else ShowSelectionIcon(text, anchor);
                return;
            }

            // 命中滚动条/标题栏/按钮/密码框，或控件支持 TextPattern 但明确无选区：直接忽略，绝不发 Ctrl+C。
            if (uia.Status is UiSelectionStatus.IgnoredControl or UiSelectionStatus.Password or UiSelectionStatus.Empty)
                return;

            // 2) UIA 不可用（老软件/自绘界面）：仅在明确文本光标且非终端时介入
            if (!ev.CursorIsIBeam || SelectionReader.IsTerminalWindow(fg)) return;

            if (mode == SelectionMode.Icon)
            {
                // 小图标模式绝不提前发 Ctrl+C：先弹待取词图标，只有用户点击图标才兜底复制
                ShowDeferredSelectionIcon(fg, anchor);
                return;
            }

            // Direct 模式：通过全部防误触检查后兜底 Ctrl+C + 还原剪贴板
            var copied = await SelectionReader.GetSelectedTextAsync(S.RestoreClipboard, cts.Token);
            if (SelectionReader.LastError is { } protectionError) { Toast(protectionError); return; }
            if (cts.IsCancellationRequested || string.IsNullOrWhiteSpace(copied)) return;
            if (copied!.Length > S.MaxSelectionChars) return;
            ShowPopupFor(copied, anchor);
        }
        catch (OperationCanceledException) { /* 新的划词覆盖了旧的 */ }
        catch (Exception ex) { Log.Warn("划词处理失败：" + ex.Message); }
    }

    async Task TranslateDeferredSelectionAsync(IntPtr targetWindow, Point anchor)
    {
        var fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg != targetWindow) return;
        if (ApplicationExclusions.IsExcluded(fg)) return;
        if (SelectionReader.IsTerminalWindow(fg))
        {
            Toast("终端窗口已禁用模拟 Ctrl+C 取词，请手动复制后翻译");
            return;
        }

        var text = await SelectionReader.GetSelectedTextPreferUiaAsync(S.RestoreClipboard, S.MaxSelectionChars);
        if (SelectionReader.LastError is { } protectionError) { Toast(protectionError); return; }
        if (string.IsNullOrWhiteSpace(text))
        {
            Toast("没有选中文本");
            return;
        }
        if (text!.Length > S.MaxSelectionChars) return;
        ShowPopupFor(text, anchor);
    }

    async Task TranslateSelectionAsync(bool fromHotkey)
    {
        if (ApplicationExclusions.ForegroundExcluded) { if (fromHotkey) Toast("当前应用已排除划词翻译"); return; }
        var text = await SelectionReader.GetSelectedTextPreferUiaAsync(S.RestoreClipboard, S.MaxSelectionChars);
        if (SelectionReader.LastError is { } protectionError) { Toast(protectionError); return; }
        if (string.IsNullOrWhiteSpace(text))
        {
            if (fromHotkey) Toast(SelectionReader.LastError ?? "没有选中文本");
            return;
        }
        Point? anchor = null;
        if (S.PopupPlace == PopupPlace.NearMouse)
            anchor = ScreenHelper.ToDip(ScreenHelper.CursorPos(), _popup);
        ShowPopupFor(text!, anchor);
    }

    async Task StartInputTranslateAsync()
    {
        if (_inputBar is { IsLoaded: true })
        {
            _inputBar.CancelAndClose();
            _inputBar = null;
        }
        if (S.SkipOwnWindow && IsOwnWindowActive())
        {
            Toast("请先点击需要输入译文的文本框");
            return;
        }
        var capture = await InputBoxBridge.CaptureAsync(S.RestoreClipboard, AppSettings.InputTranslateMaxChars);
        if (capture.Status != InputCaptureStatus.Ok)
        {
            if (!string.IsNullOrWhiteSpace(capture.Error)) Toast(capture.Error);
            return;
        }

        var bar = new InputTranslateBar(
            capture.Text,
            capture.SelectedAll,
            capture.AnchorScreenPoint,
            onConfirm: translated => _ = ApplyInputTranslationAsync(capture.TargetHwnd, translated),
            onCancel: () => { _inputBar = null; });
        bar.Closed += (_, _) => { if (ReferenceEquals(_inputBar, bar)) _inputBar = null; };
        _inputBar = bar;
        bar.Show();
        bar.Activate();
    }

    async Task ApplyInputTranslationAsync(IntPtr targetHwnd, string translated)
    {
        _inputBar = null;
        var (ok, error) = await InputBoxBridge.PasteReplacementAsync(targetHwnd, translated, S.RestoreClipboard);
        if (!ok && !string.IsNullOrWhiteSpace(error))
            Toast(error);
    }

    void ToggleSelectionMode()
    {
        S.SelectionMode = S.SelectionMode == SelectionMode.Off ? SelectionMode.Icon : SelectionMode.Off;
        SettingsService.Instance.Touch();
        Toast(S.SelectionMode == SelectionMode.Off ? "划词翻译已关闭" : "划词翻译已开启");
    }

    // ------------------------------------------------------------- 剪贴板监听

    void HookClipboard(bool enable)
    {
        if (enable == _clipboardHooked) return;
        if (enable)
        {
            _clipboardHooked = Win32.AddClipboardFormatListener(_msg.Handle);
            _lastClipSeq = Win32.GetClipboardSequenceNumber();
        }
        else
        {
            Win32.RemoveClipboardFormatListener(_msg.Handle);
            _clipboardHooked = false;
        }
    }

    void OnClipboardUpdate()
    {
        if (!S.MonitorClipboard) return;
        var seq = Win32.GetClipboardSequenceNumber();
        if (seq == _lastClipSeq) return;
        _lastClipSeq = seq;
        if (SelectionReader.IsCapturing || seq == SelectionReader.InternalSequence) return;
        if (ApplicationExclusions.ForegroundExcluded || ApplicationExclusions.IsExcluded(ClipboardSnapshot.GetClipboardOwner())) return;
        if (S.SkipOwnWindow && IsOwnWindowActive()) return;

        var text = SelectionReader.ReadText();
        if (string.IsNullOrWhiteSpace(text) || text!.Length > S.MaxSelectionChars) return;
        ShowPopupFor(text, null);
    }

    // ------------------------------------------------------------- 工具

    static bool IsOwnWindowActive()
    {
        var hwnd = Win32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        Win32.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == Environment.ProcessId;
    }

    static string TrayTip()
    {
        var hk = HotkeySpec.Parse(S.HkTranslateSelection);
        return hk.IsEmpty ? "闪译 FlashTrans" : $"闪译 FlashTrans（{hk} 翻译选中文本）";
    }

    public void Toast(string message, Action? onClick = null)
    {
        // 自绘的右下角轻提示，不走系统气泡：气泡会被专注助手静默吞掉。
        ToastWindow.Show(message, onClick);
    }

    void ReportHotkeyFailures()
    {
        if (_hotkeys.Failures.Count > 0)
            Toast(string.Join("；", _hotkeys.Failures), () => ShowSettings("hotkeys"));
    }

    public bool TryChangeHotkey(HotkeyAction action, string text, out string? error)
    {
        if (_hotkeys is not null && !_diagnosticMode) return _hotkeys.TryChange(S, action, text, out error);
        // 独立设置窗口/诊断宿主不长期注册全局键，但仍真实检查系统占用。
        using var message = new MessageWindow("FlashTrans.HotkeyCheck");
        using var check = new HotkeyManager(message.Handle);
        return check.TryChange(S, action, text, out error);
    }

    void OnSettingsChanged(AppSettings s)
    {
        ThemeService.Apply(s);
        if (!_diagnosticMode)
        {
            _hotkeys.Rebind(s);
            ReportHotkeyFailures();
            ApplyInputHooks(s);
        }
        _tray.UpdateTip(TrayTip());
        _main?.OnSettingsChanged();
        _popup?.OnSettingsChanged();
        if (s.QuickLaunchEnabled) _quickLaunch?.Refresh();
        else _quickLaunch?.Close();
        SyncDesktopShelf();
        // 「重置为默认设置」这类不经过那个复选框的改动也要跟着落地
        if (!_diagnosticMode) SyncStartup();
    }

    void SyncStartup()
    {
        if (_shuttingDown || StartupService.IsChanging) return;
        var choice = (S.RunAtStartup, S.StartupAsAdmin);
        if (_startupChoice == choice) return;
        if (StartupService.Sync(choice.RunAtStartup, choice.StartupAsAdmin))
            _startupChoice = choice;
        else
            Toast(StartupService.LastError ?? "自启动设置未生效，请在设置 → 通用重新应用。", () => ShowSettings("general"));
    }

    /// <summary>
    /// 开机自启项对齐。Run 项里存的是绝对路径，程序换过目录（升级换成带版本号的文件夹就算）
    /// 之后那条命令指向一个不存在的 exe：开机什么都不会启动，而设置里还勾着。
    /// 放到空闲时做，不占启动路径；路径没变就只读一次注册表，不写。
    /// </summary>
    void SyncStartupWhenIdle()
    {
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMilliseconds(800)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try { SyncStartup(); }
            catch (Exception ex) { Log.Warn("对齐开机自启项失败：" + ex.Message); }
        };
        timer.Start();
    }

    /// <summary>
    /// 预热挪到界面空下来之后。它要占线程池线程去做 DNS + TLS，
    /// 原来卡在 Start() 里和托盘、热键、窗口构造抢资源，把启动拖慢了。
    /// </summary>
    void WarmupWhenIdle()
    {
        if (!S.WarmupOnStart) return;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try { ProviderRegistry.WarmupFor(S.Providers); }
            catch (Exception ex) { Log.Warn("预热失败：" + ex.Message); }
        };
        timer.Start();
    }

    /// <summary>不论是否显示主窗口，都在空闲时准备弹窗；OCR 模型只在后台加载。</summary>
    void PreloadWhenIdle(bool preloadMain, bool preloadOcr)
    {
        var timer = _preloadTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_shuttingDown) return;
            if (preloadOcr) _ = OcrService.WarmupAsync(S.OcrEngine, S.OcrLang);
            try
            {
                PreloadPopup();
                if (preloadMain) EnsureMain();
            }
            catch (Exception ex) { Log.Warn("预加载窗口失败：" + ex.Message); }
        };
        timer.Start();
    }

    void CheckUpdatesWhenIdle()
    {
        if (!UpdateCheckService.ShouldAutoCheck(S, DateTimeOffset.UtcNow)) return;
        var timer = _updateTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
        {
            Interval = TimeSpan.FromSeconds(6),
        };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            if (_shuttingDown || !UpdateCheckService.ShouldAutoCheck(S, DateTimeOffset.UtcNow)) return;
            try
            {
                var result = await UpdateCheckService.CheckAsync();
                if (_shuttingDown) return;
                S.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
                SettingsService.Instance.Save();
                if (result.Ok && result.HasUpdate)
                {
                    Toast($"发现新版本 {result.LatestVersion}（点击前往 Release 下载）",
                        () => SettingsWindow.OpenUrl(result.ReleaseUrl));
                }
            }
            catch (Exception ex) { Log.Warn("自动检查更新失败：" + ex.Message); }
        };
        timer.Start();
    }

    public void Dispose()
    {
        _shuttingDown = true;
        StartupService.ChangeCompleted -= SyncStartup;
        _preloadTimer?.Stop();
        _updateTimer?.Stop();
        _shelfShowOperation?.Abort();
        SettingsService.Instance.Changed -= OnSettingsChanged;
        CloseTrayMenu();
        _selectionCts?.Cancel();
        _mouseHook.Dispose();
        _ctrlHook.Dispose();
        _hotkeys?.Dispose();
        HookClipboard(false);
        _tray?.Dispose();
        _icon?.Close();
        _popup?.Close();
        _inputBar?.Close();
        _quickLaunch?.Close();
        foreach (var shelf in _desktopShelves.Values.ToArray()) shelf.Close();
        ToastWindow.Shutdown();
        _main?.PersistGeometry();
        SettingsService.Instance.Save();
        TranslateEngine.Instance.Cache.Dispose();
        _msg?.Dispose();
    }
}
