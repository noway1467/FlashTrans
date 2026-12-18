using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FlashTrans.Services;

namespace FlashTrans.Interop;

/// <summary>读取当前选中的文本：模拟 Ctrl+C 后取剪贴板，随后恢复原内容。</summary>
public static class SelectionReader
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    public static bool IsCapturing { get; private set; }
    public static uint InternalSequence { get; private set; }
    public static string? LastError { get; private set; }
    internal static string? LastAbortReason { get; private set; }

    internal static void SetInternalCapture(bool active) => IsCapturing = active;
    internal static void MarkInternalSequence(uint sequence) => InternalSequence = sequence;

    static readonly HashSet<string> TerminalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "conhost", "powershell", "pwsh", "WindowsTerminal", "OpenConsole",
        "mintty", "wezterm-gui", "alacritty", "kitty", "hyper", "tabby",
        "putty", "xshell", "mobaxterm", "securecrt", "ttermpro",
        "fluentterminal", "cmder", "ConEmu", "ConEmu64", "ConEmuC", "ConEmuC64",
    };

    /// <summary>终端进程收到 Ctrl+C 会触发 SIGINT 中断正在运行的命令，绝不能自动模拟复制。</summary>
    internal static bool IsTerminalProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return TerminalProcesses.Contains(name);
    }

    internal static bool IsTerminalWindow(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        try
        {
            Win32.GetWindowThreadProcessId(window, out var pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            return IsTerminalProcess(proc.ProcessName);
        }
        catch { return false; }
    }

    /// <summary>
    /// 主动取词（快捷键 / 双击 Ctrl / 点击延后图标）：
    /// 优先通过 UI Automation 无剪贴板读取；读不到时仅对非终端窗口回退到 Ctrl+C + 剪贴板还原。
    /// </summary>
    public static async Task<string?> GetSelectedTextPreferUiaAsync(
        bool restoreClipboard,
        int maxChars = 5000,
        CancellationToken ct = default)
    {
        LastError = null;
        LastAbortReason = null;
        var target = Win32.GetForegroundWindow();
        if (target == IntPtr.Zero) return null;
        if (ApplicationExclusions.IsExcluded(target)) return null;

        var uia = await UiSelectionReader.TryGetSelectedTextAsync(target, null, null, maxChars, ct, timeoutMs: 500)
            .ConfigureAwait(false);
        if (uia.Status == UiSelectionStatus.Found && !string.IsNullOrWhiteSpace(uia.Text))
            return uia.Text;
        if (uia.Status == UiSelectionStatus.Password)
        {
            LastError = "密码输入框已跳过取词";
            return null;
        }
        if (IsTerminalWindow(target))
        {
            LastError = "终端窗口已禁用模拟 Ctrl+C 取词，请手动复制后翻译";
            return null;
        }
        return await GetSelectedTextAsync(restoreClipboard, ct).ConfigureAwait(false);
    }

    public static async Task<string?> GetSelectedTextAsync(bool restoreClipboard, CancellationToken ct = default)
    {
        if (!await Gate.WaitAsync(1500, ct)) return null;
        ClipboardSnapshot? backup = null;
        uint copiedSequence = 0;
        uint before = 0;
        var target = Win32.GetForegroundWindow();
        Win32.GetWindowThreadProcessId(target, out var targetPid);
        var sent = false;
        IsCapturing = true;
        LastError = null;
        LastAbortReason = null;
        try
        {
            if (ApplicationExclusions.IsExcluded(target)) return null;
            backup = restoreClipboard ? ClipboardSnapshot.Capture() : null;
            before = backup?.Sequence ?? Win32.GetClipboardSequenceNumber();

            if (ReleaseModifiers())
                await Task.Delay(12, ct).ConfigureAwait(false);
            if (Win32.GetForegroundWindow() != target) { LastAbortReason = "前台窗口在复制前改变"; return null; }
            if (Win32.GetClipboardSequenceNumber() != before) { LastAbortReason = "剪贴板在复制前被更新"; return null; }
            SendCtrlC();
            sent = true;

            string? text = null;
            // 只在序列号变了之后才去开剪贴板。OpenClipboard 是全局锁，
            // 先用零锁的 GetClipboardSequenceNumber 轮询，避免空转开关剪贴板拖住浏览器。
            for (int i = 0; i < 30; i++)
            {
                // Ctrl+C 发出后先收尾，再响应取消，避免取消留下稍后到达的剪贴板写入。
                await Task.Delay(i < 10 ? 5 : i < 20 ? 12 : 25).ConfigureAwait(false);
                if (Win32.GetClipboardSequenceNumber() == before) continue;
                if (!ClipboardSnapshot.Open()) continue;
                try
                {
                    var sequence = Win32.GetClipboardSequenceNumber();
                    if (sequence == before) continue;
                    var owner = ClipboardSnapshot.GetClipboardOwner();
                    if (ApplicationExclusions.IsExcluded(owner)) { LastAbortReason = "剪贴板来源属于已排除应用"; return null; }
                    if (!IsAcceptableOwner(owner, target, targetPid)) { LastAbortReason = "复制来源与目标进程不一致"; return null; }
                    if (Win32.GetForegroundWindow() != target) { LastAbortReason = "前台窗口在复制后改变"; return null; }
                    copiedSequence = InternalSequence = sequence;
                    var h = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
                    var ptr = h == IntPtr.Zero ? IntPtr.Zero : Win32.GlobalLock(h);
                    if (ptr != IntPtr.Zero)
                    {
                        try { text = Marshal.PtrToStringUni(ptr); }
                        finally { Win32.GlobalUnlock(h); }
                    }
                }
                finally { Win32.CloseClipboard(); }
                if (!string.IsNullOrEmpty(text)) break;
            }
            ct.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Warn("读取选中文本失败：" + ex.Message);
            return null;
        }
        finally
        {
            try
            {
                // 取消可能发生在 Ctrl+C 已发出、尚未读回之间，也必须尝试安全恢复。
                if (backup is not null && sent)
                {
                    if (copiedSequence == 0)
                    {
                        var owner = ClipboardSnapshot.GetClipboardOwner();
                        var sequence = Win32.GetClipboardSequenceNumber();
                        if (sequence != before && !ApplicationExclusions.IsExcluded(owner)
                            && IsAcceptableOwner(owner, target, targetPid))
                            copiedSequence = sequence;
                    }
                    if (copiedSequence != 0 && backup.Restore(copiedSequence))
                        InternalSequence = Win32.GetClipboardSequenceNumber();
                }
            }
            catch (Exception ex) { LastError = "剪贴板还原失败：" + ex.Message; Log.Warn(LastError); }
            finally { backup?.Dispose(); IsCapturing = false; Gate.Release(); }
        }
    }

    /// <summary>读剪贴板文本。走原生 API，一次开关只做一件事，尽快释放全局锁。</summary>
    public static string? ReadText()
    {
        if (!Win32.IsClipboardFormatAvailable(Win32.CF_UNICODETEXT)) return null;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (!Win32.OpenClipboard(IntPtr.Zero)) { Thread.Sleep(15); continue; }
            try
            {
                var h = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
                if (h == IntPtr.Zero) return null;

                var p = Win32.GlobalLock(h);
                if (p == IntPtr.Zero) return null;
                try
                {
                    // GlobalSize 是分配量，可能带填充，交给 PtrToStringUni 找结尾的 \0
                    var max = (int)Win32.GlobalSize(h) / 2;
                    return max <= 0 ? null : Marshal.PtrToStringUni(p, max)?.TrimEnd('\0');
                }
                finally { Win32.GlobalUnlock(h); }
            }
            finally { Win32.CloseClipboard(); }
        }
        return null;
    }

    /// <summary>写剪贴板文本。不做 OLE flush，避免同步刷盘造成的卡顿。</summary>
    public static void SetText(string text) => WriteText(text);

    /// <summary>写剪贴板文本并返回是否写入成功（原位替换等场景需确认写入结果）。</summary>
    internal static bool WriteText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (!Win32.OpenClipboard(IntPtr.Zero)) { Thread.Sleep(15); continue; }

            var bytes = (IntPtr)((text.Length + 1) * 2);
            var hMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, bytes);
            if (hMem == IntPtr.Zero) { Win32.CloseClipboard(); return false; }

            try
            {
                var p = Win32.GlobalLock(hMem);
                if (p == IntPtr.Zero) { Win32.GlobalFree(hMem); return false; }
                try { Marshal.Copy((text + '\0').ToCharArray(), 0, p, text.Length + 1); }
                finally { Win32.GlobalUnlock(hMem); }

                Win32.EmptyClipboard();
                // 交给系统后不能再 GlobalFree，所有权已转移
                if (Win32.SetClipboardData(Win32.CF_UNICODETEXT, hMem) == IntPtr.Zero)
                {
                    Win32.GlobalFree(hMem);
                    return false;
                }
                return true;
            }
            finally { Win32.CloseClipboard(); }
        }
        return false;
    }

    /// <summary>以标准 CF_DIB 格式写入图片，避免依赖 WPF 的延迟渲染。</summary>
    public static void SetImage(CapturedImage image)
    {
        SetImageAndText(image, null);
    }

    /// <summary>一次性写入图片和可选文字，避免后写的文字覆盖图片格式。</summary>
    public static void SetImageAndText(CapturedImage image, string? text)
    {
        if (image.Width <= 0 || image.Height <= 0)
            throw new ArgumentException("图片尺寸无效。", nameof(image));

        var pixelBytes = checked(image.Stride * image.Height);
        var totalBytes = checked((long)40 + pixelBytes);
        IntPtr dib = IntPtr.Zero;
        IntPtr textMem = IntPtr.Zero;
        // EmptyClipboard 后必须有有效拥有者；不能依赖已经关闭的截图窗口或空 HWND。
        var owner = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (owner == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "创建图片剪贴板拥有者失败。");
        try
        {
            // 大图先准备好像素，再短暂持有系统剪贴板锁，避免写图期间阻塞其它程序。
            dib = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (IntPtr)totalBytes);
            if (dib == IntPtr.Zero) throw new InvalidOperationException("分配图片剪贴板内存失败。");
            WriteDib(dib, image, pixelBytes);
            if (!string.IsNullOrEmpty(text))
            {
                var textBytes = checked((text.Length + 1) * 2);
                textMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (IntPtr)textBytes);
                if (textMem == IntPtr.Zero) throw new InvalidOperationException("分配文字剪贴板内存失败。");
                WriteText(textMem, text);
            }

            var wait = Stopwatch.StartNew();
            while (!Win32.OpenClipboard(owner))
            {
                if (wait.ElapsedMilliseconds >= 1500)
                    throw new InvalidOperationException("剪贴板正被其他程序占用，图片未复制。");
                Thread.Sleep(25);
            }
            try
            {
                if (!Win32.EmptyClipboard())
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "清空剪贴板失败。");
                if (Win32.SetClipboardData(Win32.CF_DIB, dib) == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "写入图片剪贴板数据失败。");
                dib = IntPtr.Zero;

                if (textMem != IntPtr.Zero)
                {
                    if (Win32.SetClipboardData(Win32.CF_UNICODETEXT, textMem) == IntPtr.Zero)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "写入文字剪贴板数据失败。");
                    textMem = IntPtr.Zero;
                }
                InternalSequence = Win32.GetClipboardSequenceNumber();
            }
            finally { Win32.CloseClipboard(); }
        }
        finally
        {
            if (dib != IntPtr.Zero) Win32.GlobalFree(dib);
            if (textMem != IntPtr.Zero) Win32.GlobalFree(textMem);
            DestroyWindow(owner);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr window);

    static unsafe void WriteDib(IntPtr hMem, CapturedImage image, int pixelBytes)
    {
        var p = Win32.GlobalLock(hMem);
        if (p == IntPtr.Zero) throw new InvalidOperationException("锁定图片剪贴板内存失败。");
        try
        {
            Marshal.WriteInt32(p, 0, 40);
            Marshal.WriteInt32(p, 4, image.Width);
            Marshal.WriteInt32(p, 8, image.Height);
            Marshal.WriteInt16(p, 12, 1);
            Marshal.WriteInt16(p, 14, 32);
            Marshal.WriteInt32(p, 16, 0);
            Marshal.WriteInt32(p, 20, pixelBytes);
            Marshal.WriteInt32(p, 24, 3780);
            Marshal.WriteInt32(p, 28, 3780);
            Marshal.WriteInt32(p, 32, 0);
            Marshal.WriteInt32(p, 36, 0);
            var stride = image.Stride;
            var height = image.Height;
            fixed (byte* srcBase = image.Pixels)
            {
                var dstBase = (byte*)p + 40;
                for (var y = 0; y < height; y++)
                {
                    var srcRow = srcBase + (long)(height - 1 - y) * stride;
                    var dstRow = dstBase + (long)y * stride;
                    Buffer.MemoryCopy(srcRow, dstRow, stride, stride);
                }
            }
        }
        finally { Win32.GlobalUnlock(hMem); }
    }

    static void WriteText(IntPtr hMem, string text)
    {
        var p = Win32.GlobalLock(hMem);
        if (p == IntPtr.Zero) throw new InvalidOperationException("锁定文字剪贴板内存失败。");
        try { Marshal.Copy((text + '\0').ToCharArray(), 0, p, text.Length + 1); }
        finally { Win32.GlobalUnlock(hMem); }
    }

    /// <summary>
    /// 校验剪贴板写入者是否可视为本次目标窗口的复制：
    /// 1) 属主 PID 一致（最常见）；
    /// 2) 属主句柄为空（部分原生/WPF 程序以 OpenClipboard(NULL) 写入，无属主句柄）；
    /// 3) 前台是 ApplicationFrameHost（UWP/新版记事本/终端等由宿主窗口托管子进程写入）；
    /// 4) 同名多进程架构（如 Chrome/Edge/Electron 渲染进程与主窗进程分属不同 PID）。
    /// </summary>
    static bool IsAcceptableOwner(IntPtr owner, IntPtr target, uint targetPid)
    {
        if (owner == IntPtr.Zero) return true;
        Win32.GetWindowThreadProcessId(owner, out var ownerPid);
        return IsAcceptableOwnerProcess(ownerPid, targetPid);
    }

    internal static bool IsAcceptableOwnerProcess(uint ownerPid, uint targetPid)
    {
        if (ownerPid == targetPid) return true;
        if (ownerPid == 0 || targetPid == 0) return true;
        try
        {
            using var targetProc = Process.GetProcessById((int)targetPid);
            if (string.Equals(targetProc.ProcessName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                return true;
            using var ownerProc = Process.GetProcessById((int)ownerPid);
            return string.Equals(targetProc.ProcessName, ownerProc.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>热键可能仍按住 Alt/Shift/Win，先释放左右修饰键，否则 Ctrl+C 会变成其他组合键。</summary>
    static bool ReleaseModifiers()
    {
        var inputs = new List<INPUT>(6);
        foreach (var vk in (int[])[Win32.VK_LMENU, Win32.VK_RMENU, Win32.VK_LSHIFT, Win32.VK_RSHIFT, Win32.VK_LWIN, Win32.VK_RWIN])
            if ((Win32.GetAsyncKeyState(vk) & 0x8000) != 0)
                inputs.Add(KeyInput((ushort)vk, up: true));
        if (inputs.Count == 0) return false;
        Win32.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        return true;
    }

    static void SendCtrlC()
    {
        // 无论用户此时是否正在松开 Ctrl，都在一次原子 SendInput 中显式包裹 Ctrl+C：
        // 避免之前先检查 ctrlHeld==true 后、用户在 C 发出前 1ms 抬手导致把选中文本替换成字母 c。
        INPUT[] seq =
        [
            KeyInput(Win32.VK_CONTROL, up: false),
            KeyInput(Win32.VK_C, up: false),
            KeyInput(Win32.VK_C, up: true),
            KeyInput(Win32.VK_CONTROL, up: true),
        ];
        Win32.SendInput((uint)seq.Length, seq, Marshal.SizeOf<INPUT>());
    }

    static INPUT KeyInput(ushort vk, bool up) => new()
    {
        type = Win32.INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? Win32.KEYEVENTF_KEYUP : 0 }
        }
    };

    static INPUT KeyInput(int vk, bool up) => KeyInput((ushort)vk, up);
}
