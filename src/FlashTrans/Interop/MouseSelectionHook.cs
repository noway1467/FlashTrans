using System.Runtime.InteropServices;
using FlashTrans.Services;

namespace FlashTrans.Interop;

/// <summary>一次可能产生文本选区的鼠标交互快照。</summary>
public readonly record struct MouseSelectionEvent(
    POINT Point,
    POINT DownPoint,
    IntPtr TargetWindow,
    bool IsDoubleClick,
    bool CursorIsIBeam);

/// <summary>低级鼠标钩子：识别「拖选」和「双击选词」，过滤拖窗口、桌面框选与跨窗拖拽。</summary>
public sealed class MouseSelectionHook : IDisposable
{
    const int DragThreshold = 8;
    const int DoubleClickMs = 420;
    static readonly IntPtr StandardIBeamCursor = Win32.LoadCursor(IntPtr.Zero, (IntPtr)Win32.IDC_IBEAM);

    static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
    };

    readonly Win32.HookProc _proc;   // 必须保持引用，否则会被 GC 回收导致钩子失效
    IntPtr _hook;
    POINT _downAt;
    int _downTick;
    IntPtr _downRootHwnd;
    RECT _downRootRect;
    bool _hasDownRect;
    bool _downCursorIsIBeam;
    bool _otherButtonPressed;
    int _lastUpTick;
    POINT _lastUpAt;

    /// <summary>检测到潜在划词或双击选词（已过滤桌面、跨窗口与移动/缩放窗口）。</summary>
    public event Action<MouseSelectionEvent>? SelectionMade;

    /// <summary>鼠标左键按下时触发（用于立即收起已显示但未点击的划词小图标）。</summary>
    public event Action<POINT>? PointerDown;

    /// <summary>返回 true 表示当前应当忽略（例如焦点在本程序窗口上）。</summary>
    public Func<bool>? ShouldIgnore { get; set; }

    /// <summary>需要按住的修饰键，none 表示不要求。</summary>
    public string RequiredModifier { get; set; } = "none";

    public bool IsRunning => _hook != IntPtr.Zero;

    public MouseSelectionHook() => _proc = HookCallback;

    public void Start()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _proc, Win32.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log.Warn("鼠标钩子安装失败：" + Marshal.GetLastWin32Error());
    }

    public void Stop()
    {
        if (_hook == IntPtr.Zero) return;
        Win32.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    /// <summary>休眠唤醒后重挂鼠标钩子，防止系统静默摘钩导致划词突然失灵。</summary>
    public void Refresh()
    {
        if (!IsRunning) return;
        Stop();
        Start();
    }

    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
        try
        {
            var msg = wParam.ToInt32();
            if (msg is Win32.WM_RBUTTONDOWN or Win32.WM_MBUTTONDOWN)
            {
                _otherButtonPressed = true;
            }
            else if (msg is Win32.WM_LBUTTONDOWN or Win32.WM_LBUTTONUP or Win32.WM_LBUTTONDBLCLK)
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                switch (msg)
                {
                    case Win32.WM_LBUTTONDOWN:
                        _downAt = data.pt;
                        _downTick = Environment.TickCount;
                        _otherButtonPressed = false;
                        _downCursorIsIBeam = IsIBeamCursor();
                        _downRootHwnd = GetRootWindowAt(data.pt);
                        _hasDownRect = _downRootHwnd != IntPtr.Zero && Win32.GetWindowRect(_downRootHwnd, out _downRootRect);
                        PointerDown?.Invoke(data.pt);
                        break;

                    case Win32.WM_LBUTTONDBLCLK:
                        TryFireAt(data.pt, data.pt, dragged: false, isDoubleClick: true);
                        break;

                    case Win32.WM_LBUTTONUP:
                        var now = Environment.TickCount;
                        var dragged = Math.Abs(data.pt.X - _downAt.X) >= DragThreshold ||
                                      Math.Abs(data.pt.Y - _downAt.Y) >= DragThreshold;
                        // 双击有时不产生 DBLCLK（WH_MOUSE_LL 默认只发 DOWN/UP），用两次抬起的间隔兜底
                        var doubled = now - _lastUpTick <= DoubleClickMs &&
                                      Math.Abs(data.pt.X - _lastUpAt.X) < 5 &&
                                      Math.Abs(data.pt.Y - _lastUpAt.Y) < 5;
                        _lastUpTick = now;
                        _lastUpAt = data.pt;
                        if (!_otherButtonPressed && (dragged || doubled))
                            TryFireAt(data.pt, dragged ? _downAt : data.pt, dragged, isDoubleClick: !dragged && doubled);
                        break;
                }
            }
        }
        catch (Exception ex) { Log.Warn("鼠标钩子异常：" + ex.Message); }

        return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    void TryFireAt(POINT upPt, POINT downPt, bool dragged, bool isDoubleClick)
    {
        if (!ModifierOk()) return;
        if (ShouldIgnore?.Invoke() == true) return;
        if (Win32.IsNativeMenuActive()) return;

        var upRoot = GetRootWindowAt(upPt);
        if (upRoot == IntPtr.Zero || IsShellWindow(upRoot)) return;

        if (dragged)
        {
            // 按下与松开不在同一顶层窗口（跨窗拖放），或拖动过程中窗口发生位移/缩放（拖标题栏/改大小），均不是划词。
            if (_downRootHwnd == IntPtr.Zero || _downRootHwnd != upRoot) return;
            if (_hasDownRect && Win32.GetWindowRect(upRoot, out var upRect) && !SameRect(_downRootRect, upRect))
                return;
        }

        var cursorIsIBeam = _downCursorIsIBeam || IsIBeamCursor();
        SelectionMade?.Invoke(new MouseSelectionEvent(upPt, downPt, upRoot, isDoubleClick, cursorIsIBeam));
    }

    static IntPtr GetRootWindowAt(POINT pt)
    {
        var hwnd = Win32.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
        return root != IntPtr.Zero ? root : hwnd;
    }

    static bool IsIBeamCursor()
    {
        if (StandardIBeamCursor == IntPtr.Zero) return false;
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        return Win32.GetCursorInfo(ref info)
            && (info.flags & Win32.CURSOR_SHOWING) != 0
            && info.hCursor == StandardIBeamCursor;
    }

    internal static bool SameRect(RECT a, RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    internal static bool IsShellClassName(string? className) =>
        !string.IsNullOrWhiteSpace(className) && ShellWindowClasses.Contains(className.Trim());

    internal static bool IsShellWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var buf = new char[64];
        var len = Win32.GetClassName(hwnd, buf, buf.Length);
        return len > 0 && IsShellClassName(new string(buf, 0, len));
    }

    /// <summary>
    /// 离开鼠标钩子回调后调用：检测按下点是否落在非客户区（标题栏、边框、系统滚动条等）。
    /// 使用带 50ms 超时的 SendMessageTimeout，避免被卡死窗口拖住。
    /// </summary>
    internal static bool IsClientAreaHit(IntPtr rootWindow, POINT screenPt)
    {
        if (rootWindow == IntPtr.Zero) return false;
        var lParam = (IntPtr)(uint)((screenPt.Y << 16) | (screenPt.X & 0xFFFF));
        var ok = Win32.SendMessageTimeout(
            rootWindow, Win32.WM_NCHITTEST, IntPtr.Zero, lParam,
            Win32.SMTO_ABORTIFHUNG, 50, out var hit);
        if (ok == IntPtr.Zero) return true; // 超时不阻塞，交由后续 UIA 判定
        return !IsNonClientHitCode((int)hit.ToInt64());
    }

    /// <summary>明确的非客户区命中码：标题栏、系统菜单、滚动条、最小化/最大化/关闭按钮、缩放边框。</summary>
    internal static bool IsNonClientHitCode(int hit) => hit is >= 2 and <= 21;

    bool ModifierOk() => RequiredModifier.ToLowerInvariant() switch
    {
        // 低级鼠标钩子在其他程序前台时触发，WPF Keyboard.Modifiers 读的是本线程输入状态会过时；
        // 必须用 GetAsyncKeyState 读取实时物理按键状态。
        "ctrl" => (Win32.GetAsyncKeyState(Win32.VK_CONTROL) & 0x8000) != 0,
        "alt" => (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0,
        "shift" => (Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0,
        _ => true
    };

    public void Dispose() => Stop();
}
