using System.Diagnostics;
using System.Runtime.InteropServices;
using FlashTrans.Core;
using FlashTrans.Services;

namespace FlashTrans.Interop;

public enum InputCaptureStatus
{
    Ok,
    Excluded,
    Empty,
    TooLong,
    ClipboardProtected,
    Aborted,
    Failed,
}

public sealed record InputCaptureResult(
    InputCaptureStatus Status,
    string Text,
    bool SelectedAll,
    IntPtr TargetHwnd,
    POINT AnchorScreenPoint,
    string? Error = null);

/// <summary>
/// 输入框原位翻译桥接器：
/// 1) 优先读取当前选区；若无选区则自动 Ctrl+A 读取整个输入框，并强制执行安全字数上限；
/// 2) 读完立即无损还原用户剪贴板（悬浮预览期间剪贴板始终保持原样）；
/// 3) 用户按 Enter 确认后恢复原窗口焦点、发送 Ctrl+V 替换并再次无损还原剪贴板。
/// </summary>
public static class InputBoxBridge
{
    static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>尝试定位当前输入光标的屏幕物理坐标；取不到时回退鼠标位置。</summary>
    public static POINT GetCaretOrCursorScreenPoint(IntPtr targetHwnd)
    {
        if (targetHwnd != IntPtr.Zero)
        {
            var threadId = Win32.GetWindowThreadProcessId(targetHwnd, out _);
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (Win32.GetGUIThreadInfo(threadId, ref info) && info.hwndCaret != IntPtr.Zero)
            {
                var pt = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Bottom };
                if (Win32.ClientToScreen(info.hwndCaret, ref pt))
                    return pt;
            }
        }
        return ScreenHelper.CursorPos();
    }

    public static async Task<InputCaptureResult> CaptureAsync(
        bool restoreClipboard,
        int maxChars = AppSettings.InputTranslateMaxChars,
        bool checkExclusions = true,
        CancellationToken ct = default)
    {
        if (!await Gate.WaitAsync(1500, ct))
            return new(InputCaptureStatus.Aborted, "", false, IntPtr.Zero, ScreenHelper.CursorPos(), "请稍候再试");

        ClipboardSnapshot? backup = null;
        uint before = 0;
        uint copiedSeq = 0;
        var sentCopy = false;
        var target = Win32.GetForegroundWindow();
        Win32.GetWindowThreadProcessId(target, out var targetPid);
        var anchor = GetCaretOrCursorScreenPoint(target);

        SelectionReader.SetInternalCapture(true);
        try
        {
            if (target == IntPtr.Zero)
                return new(InputCaptureStatus.Aborted, "", false, IntPtr.Zero, anchor, "未找到活动输入窗口");
            if (checkExclusions && ApplicationExclusions.IsExcluded(target))
                return new(InputCaptureStatus.Excluded, "", false, target, anchor, "当前应用已排除划词与原位翻译");

            try
            {
                backup = restoreClipboard ? ClipboardSnapshot.Capture() : null;
            }
            catch (Exception ex)
            {
                return new(InputCaptureStatus.ClipboardProtected, "", false, target, anchor, ex.Message);
            }

            before = backup?.Sequence ?? Win32.GetClipboardSequenceNumber();

            if (ReleaseAllModifiers())
                await Task.Delay(18, ct).ConfigureAwait(false);
            if (Win32.GetForegroundWindow() != target)
                return new(InputCaptureStatus.Aborted, "", false, target, anchor, "目标窗口已切换");
            if (Win32.GetClipboardSequenceNumber() != before)
                return new(InputCaptureStatus.Aborted, "", false, target, anchor, "剪贴板在取词前发生变化");

            // 第一步：优先尝试读取已有选区
            SendCtrlKey(Win32.VK_C);
            sentCopy = true;
            var (text, seq) = await WaitClipboardTextAsync(before, target, targetPid, fastTimeout: true, ct)
                .ConfigureAwait(false);
            if (seq != 0) copiedSeq = seq;

            var selectedAll = false;
            if (string.IsNullOrEmpty(text))
            {
                // 第二步：未选中文本时，自动全选当前输入框后再复制
                if (Win32.GetForegroundWindow() != target)
                    return new(InputCaptureStatus.Aborted, "", false, target, anchor, "目标窗口已切换");

                SendCtrlKey(Win32.VK_A);
                await Task.Delay(40, ct).ConfigureAwait(false);

                if (Win32.GetForegroundWindow() != target)
                    return new(InputCaptureStatus.Aborted, "", false, target, anchor, "目标窗口已切换");

                var beforeAll = Win32.GetClipboardSequenceNumber();
                SendCtrlKey(Win32.VK_C);
                (text, seq) = await WaitClipboardTextAsync(beforeAll, target, targetPid, fastTimeout: false, ct)
                    .ConfigureAwait(false);
                if (seq != 0) copiedSeq = seq;
                selectedAll = true;
            }

            if (string.IsNullOrWhiteSpace(text))
                return new(InputCaptureStatus.Empty, "", selectedAll, target, anchor, "当前输入框没有可翻译的文本");

            if (text.Length > maxChars)
                return new(InputCaptureStatus.TooLong, "", selectedAll, target, anchor,
                    $"内容过长（{text.Length} 字，上限 {maxChars} 字），请先手动选中要翻译的片段");

            return new(InputCaptureStatus.Ok, text, selectedAll, target, anchor);
        }
        catch (OperationCanceledException)
        {
            return new(InputCaptureStatus.Aborted, "", false, target, anchor);
        }
        catch (Exception ex)
        {
            Log.Warn("输入框原位读取失败：" + ex.Message);
            return new(InputCaptureStatus.Failed, "", false, target, anchor, "读取输入框失败：" + ex.Message);
        }
        finally
        {
            try
            {
                if (backup is not null && sentCopy)
                {
                    if (copiedSeq == 0)
                    {
                        var seqNow = Win32.GetClipboardSequenceNumber();
                        var owner = ClipboardSnapshot.GetClipboardOwner();
                        if (seqNow != before && IsAcceptableOwner(owner, target, targetPid))
                            copiedSeq = seqNow;
                    }
                    if (copiedSeq != 0 && backup.Restore(copiedSeq))
                        SelectionReader.MarkInternalSequence(Win32.GetClipboardSequenceNumber());
                }
            }
            catch (Exception ex)
            {
                Log.Warn("输入框读取后剪贴板还原失败：" + ex.Message);
            }
            finally
            {
                backup?.Dispose();
                SelectionReader.SetInternalCapture(false);
                Gate.Release();
            }
        }
    }

    /// <summary>切回原目标窗口并粘贴译文替换选中内容，随后无损还原用户剪贴板。</summary>
    public static async Task<(bool Ok, string? Error)> PasteReplacementAsync(
        IntPtr targetHwnd,
        string replacement,
        bool restoreClipboard,
        CancellationToken ct = default)
    {
        if (targetHwnd == IntPtr.Zero) return (false, "目标窗口已失效");
        if (!await Gate.WaitAsync(1500, ct)) return (false, "正在处理其他剪贴板操作");

        ClipboardSnapshot? backup = null;
        uint writtenSeq = 0;
        SelectionReader.SetInternalCapture(true);
        try
        {
            if (!Win32.ForceForegroundWindow(targetHwnd))
            {
                // 即使 ForceForegroundWindow 返回 false，也给一小段窗口期再确认前台句柄
            }
            var focused = false;
            for (var i = 0; i < 20; i++)
            {
                if (Win32.GetForegroundWindow() == targetHwnd) { focused = true; break; }
                await Task.Delay(12, ct).ConfigureAwait(false);
            }
            if (!focused)
                return (false, "未能恢复原输入框焦点，译文未自动替换");

            // 等目标控件恢复焦点并就绪
            await Task.Delay(30, ct).ConfigureAwait(false);

            try
            {
                backup = restoreClipboard ? ClipboardSnapshot.Capture() : null;
            }
            catch (Exception ex)
            {
                return (false, "剪贴板保护拦截：" + ex.Message);
            }

            if (!SelectionReader.WriteText(replacement))
                return (false, "写入剪贴板失败");
            writtenSeq = Win32.GetClipboardSequenceNumber();
            SelectionReader.MarkInternalSequence(writtenSeq);

            if (ReleaseAllModifiers())
                await Task.Delay(12, ct).ConfigureAwait(false);
            if (Win32.GetForegroundWindow() != targetHwnd)
                return (false, "粘贴前焦点已切换，已取消替换");

            SendCtrlKey(Win32.VK_V);
            // 给目标应用足够时间完成粘贴消费，再恢复原剪贴板
            await Task.Delay(130, ct).ConfigureAwait(false);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消替换");
        }
        catch (Exception ex)
        {
            Log.Warn("原位替换失败：" + ex.Message);
            return (false, "原位替换失败：" + ex.Message);
        }
        finally
        {
            try
            {
                if (backup is not null && writtenSeq != 0 && backup.Restore(writtenSeq))
                    SelectionReader.MarkInternalSequence(Win32.GetClipboardSequenceNumber());
            }
            catch (Exception ex)
            {
                Log.Warn("原位替换后剪贴板还原失败：" + ex.Message);
            }
            finally
            {
                backup?.Dispose();
                SelectionReader.SetInternalCapture(false);
                Gate.Release();
            }
        }
    }

    static async Task<(string? Text, uint Sequence)> WaitClipboardTextAsync(
        uint beforeSeq, IntPtr target, uint targetPid, bool fastTimeout, CancellationToken ct)
    {
        var attempts = fastTimeout ? 16 : 26;
        for (var i = 0; i < attempts; i++)
        {
            await Task.Delay(i < 8 ? 6 : i < 16 ? 12 : 20, ct).ConfigureAwait(false);
            if (Win32.GetClipboardSequenceNumber() == beforeSeq) continue;
            if (!ClipboardSnapshot.Open()) continue;
            try
            {
                var seq = Win32.GetClipboardSequenceNumber();
                if (seq == beforeSeq) continue;
                var owner = ClipboardSnapshot.GetClipboardOwner();
                if (!IsAcceptableOwner(owner, target, targetPid)) return (null, 0);
                if (Win32.GetForegroundWindow() != target) return (null, 0);
                SelectionReader.MarkInternalSequence(seq);

                var h = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
                var ptr = h == IntPtr.Zero ? IntPtr.Zero : Win32.GlobalLock(h);
                if (ptr != IntPtr.Zero)
                {
                    try { return (Marshal.PtrToStringUni(ptr), seq); }
                    finally { Win32.GlobalUnlock(h); }
                }
                return (null, seq);
            }
            finally { Win32.CloseClipboard(); }
        }
        return (null, 0);
    }

    static bool IsAcceptableOwner(IntPtr owner, IntPtr target, uint targetPid)
    {
        if (owner == IntPtr.Zero) return true;
        Win32.GetWindowThreadProcessId(owner, out var ownerPid);
        if (ownerPid == targetPid || ownerPid == 0 || targetPid == 0) return true;
        try
        {
            using var targetProc = Process.GetProcessById((int)targetPid);
            if (string.Equals(targetProc.ProcessName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                return true;
            using var ownerProc = Process.GetProcessById((int)ownerPid);
            return string.Equals(targetProc.ProcessName, ownerProc.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static bool ReleaseAllModifiers()
    {
        var inputs = new List<INPUT>(8);
        foreach (var vk in (int[])[
            Win32.VK_LCONTROL, Win32.VK_RCONTROL, Win32.VK_LMENU, Win32.VK_RMENU,
            Win32.VK_LSHIFT, Win32.VK_RSHIFT, Win32.VK_LWIN, Win32.VK_RWIN])
        {
            if ((Win32.GetAsyncKeyState(vk) & 0x8000) != 0)
                inputs.Add(KeyInput((ushort)vk, up: true));
        }
        if (inputs.Count == 0) return false;
        Win32.SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        return true;
    }

    static void SendCtrlKey(int vk)
    {
        INPUT[] seq =
        [
            KeyInput(Win32.VK_CONTROL, up: false),
            KeyInput((ushort)vk, up: false),
            KeyInput((ushort)vk, up: true),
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
}
