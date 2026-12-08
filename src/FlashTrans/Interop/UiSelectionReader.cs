using System.Runtime.InteropServices;
using System.Text;
using FlashTrans.Services;

namespace FlashTrans.Interop;

internal enum UiSelectionStatus
{
    /// <summary>成功通过 UI Automation 无剪贴板读取到选中文本。</summary>
    Found,
    /// <summary>控件支持 TextPattern，但当前明确没有任何选中文本。</summary>
    Empty,
    /// <summary>命中非文本交互控件（滚动条/标题栏/滑块/按钮/标签页等），应忽略。</summary>
    IgnoredControl,
    /// <summary>命中密码输入框，禁止读取。</summary>
    Password,
    /// <summary>当前控件不支持 UIA TextPattern，或查询超时/不可用。</summary>
    Unavailable,
}

internal readonly record struct UiSelectionResult(UiSelectionStatus Status, string? Text = null);

/// <summary>
/// 通过系统原生 COM UI Automation（UIAutomationCore.dll）无感读取当前选中文本：
/// 不发送 Ctrl+C，不触碰系统剪贴板，不污染 Win+V 剪贴板历史。
/// 槽位严格依据 Windows SDK 的 UIAutomationClient.h。
/// </summary>
internal static class UiSelectionReader
{
    const uint CLSCTX_INPROC_SERVER = 0x1;
    const uint COINIT_MULTITHREADED = 0x0;
    const int UIA_TextPatternId = 10014;
    const int MaxAncestorDepth = 6;
    const int MaxSelectionRanges = 32;

    static readonly Guid ClsidCUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    static readonly Guid IidIUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    static readonly Guid IidIUIAutomationTextPattern = new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a");
    internal static string? LastDiagnostic { get; private set; }

    /// <summary>
    /// 在 MTA 后台线程异步查询 UIA 选区并带超时保护，绝不阻塞 WPF STA 线程，也不受卡死外部窗口拖累。
    /// </summary>
    internal static async Task<UiSelectionResult> TryGetSelectedTextAsync(
        IntPtr targetWindow,
        POINT? downPoint,
        POINT? upPoint,
        int maxChars,
        CancellationToken ct = default,
        int timeoutMs = 500)
    {
        LastDiagnostic = null;
        if (targetWindow == IntPtr.Zero || ApplicationExclusions.IsExcluded(targetWindow))
        {
            LastDiagnostic = "target-invalid-or-excluded";
            return new(UiSelectionStatus.Unavailable);
        }

        var work = Task.Run(() => ReadCore(targetWindow, downPoint, upPoint, maxChars));
        var delay = Task.Delay(timeoutMs, ct);
        var finished = await Task.WhenAny(work, delay).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(finished, work))
        {
            LastDiagnostic = $"timeout({timeoutMs}ms)";
            return new(UiSelectionStatus.Unavailable);
        }
        return await work.ConfigureAwait(false);
    }

    internal static bool IsNonTextInteractiveControl(int controlType) => controlType is
        50000 or // Button
        50002 or // CheckBox
        50009 or // Menu
        50010 or // MenuBar
        50011 or // MenuItem
        50013 or // RadioButton
        50014 or // ScrollBar
        50015 or // Slider
        50019 or // TabItem
        50027 or // Thumb
        50031 or // SplitButton
        50034 or // Header
        50035 or // HeaderItem
        50037;   // TitleBar

    static UiSelectionResult ReadCore(IntPtr targetWindow, POINT? downPoint, POINT? upPoint, int maxChars)
    {
        Win32.GetWindowThreadProcessId(targetWindow, out var targetPid);
        if (targetPid == 0) return new(UiSelectionStatus.Unavailable);

        var hrInit = CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        var needUninit = hrInit is 0 or 1; // S_OK / S_FALSE
        if (hrInit < 0 && hrInit != unchecked((int)0x80010106)) // RPC_E_CHANGED_MODE 可沿用现有 apartment
            return new(UiSelectionStatus.Unavailable);

        try
        {
            var clsid = ClsidCUIAutomation;
            var iid = IidIUIAutomation;
            if (CoCreateInstance(in clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, in iid, out var uiaPtr) < 0 || uiaPtr == 0)
                return new(UiSelectionStatus.Unavailable);

            using var uia = new NativeCom(uiaPtr);

            using var walker = GetControlViewWalker(uia.Pointer);

            // 鼠标划词场景先检查按下点命中的控件及其直接祖先类型（如 Button/TabItem 内部的 TextBlock），
            // 滤掉滚动条/标题栏/滑块/按钮/标签页等非文本交互。
            if (downPoint.HasValue)
            {
                using var downEl = ElementFromPoint(uia.Pointer, downPoint.Value);
                if (downEl is not null && IsTargetElement(downEl.Pointer, targetPid))
                {
                    var hitStatus = ClassifyDownElement(downEl.Pointer, walker?.Pointer ?? 0, targetPid);
                    if (hitStatus is UiSelectionStatus.Password or UiSelectionStatus.IgnoredControl)
                        return new(hitStatus);
                }
            }

            var readLimit = Math.Clamp(maxChars + 2, 256, 65536);
            var sawTextPattern = false;

            // 1) 优先查当前焦点控件（编辑器、输入框、文档、浏览器焦点页等）
            using (var focused = GetFocusedElement(uia.Pointer))
            {
                if (focused is null)
                {
                    LastDiagnostic = "focused-null";
                }
                else if (!IsTargetElement(focused.Pointer, targetPid))
                {
                    LastDiagnostic = "focused-pid-mismatch";
                }
                else
                {
                    var res = ReadFromElementOrAncestors(focused.Pointer, walker?.Pointer ?? 0, targetPid, readLimit, ref sawTextPattern);
                    if (res.Status is UiSelectionStatus.Found or UiSelectionStatus.Password)
                        return res;
                    LastDiagnostic = $"focused-status={res.Status}";
                }
            }

            // 2) 再查鼠标抬起点命中的控件（如只读文本/网页未移动焦点时）
            if (upPoint.HasValue)
            {
                using var hit = ElementFromPoint(uia.Pointer, upPoint.Value);
                if (hit is not null && IsTargetElement(hit.Pointer, targetPid))
                {
                    var res = ReadFromElementOrAncestors(hit.Pointer, walker?.Pointer ?? 0, targetPid, readLimit, ref sawTextPattern);
                    if (res.Status is UiSelectionStatus.Found or UiSelectionStatus.Password)
                        return res;
                }
            }

            return new(sawTextPattern ? UiSelectionStatus.Empty : UiSelectionStatus.Unavailable);
        }
        catch (Exception ex)
        {
            Log.Warn("UIA 无感取词异常：" + ex.Message);
            return new(UiSelectionStatus.Unavailable);
        }
        finally
        {
            if (needUninit) CoUninitialize();
        }
    }

    static UiSelectionStatus ClassifyDownElement(nint startElement, nint walker, uint targetPid)
    {
        NativeCom? ownedCurrent = null;
        var current = startElement;
        try
        {
            for (var depth = 0; depth <= 3 && current != 0; depth++)
            {
                if (depth > 0 && !IsTargetElement(current, targetPid))
                    break;
                if (IsPasswordElement(current))
                    return UiSelectionStatus.Password;
                if (TryGetControlType(current, out var controlType))
                {
                    if (IsNonTextInteractiveControl(controlType))
                        return UiSelectionStatus.IgnoredControl;
                    // 已经命中可编辑/文档容器，停止向上，避免误判外层框架控件
                    if (controlType is 50004 or 50030)
                        break;
                }
                if (walker == 0 || depth == 3) break;
                var next = GetParentElement(walker, current);
                ownedCurrent?.Dispose();
                ownedCurrent = next;
                current = ownedCurrent?.Pointer ?? 0;
            }
            return UiSelectionStatus.Unavailable;
        }
        finally
        {
            ownedCurrent?.Dispose();
        }
    }

    static UiSelectionResult ReadFromElementOrAncestors(
        nint startElement,
        nint walker,
        uint targetPid,
        int readLimit,
        ref bool sawTextPattern)
    {
        NativeCom? ownedCurrent = null;
        var current = startElement;
        try
        {
            for (var depth = 0; depth <= MaxAncestorDepth && current != 0; depth++)
            {
                if (depth > 0 && !IsTargetElement(current, targetPid))
                    break;
                if (IsPasswordElement(current))
                    return new(UiSelectionStatus.Password);

                if (TryReadTextPattern(current, readLimit, out var text))
                {
                    sawTextPattern = true;
                    if (!string.IsNullOrWhiteSpace(text))
                        return new(UiSelectionStatus.Found, text);
                }

                if (walker == 0 || depth == MaxAncestorDepth) break;
                var next = GetParentElement(walker, current);
                ownedCurrent?.Dispose();
                ownedCurrent = next;
                current = ownedCurrent?.Pointer ?? 0;
            }
            return new(sawTextPattern ? UiSelectionStatus.Empty : UiSelectionStatus.Unavailable);
        }
        finally
        {
            ownedCurrent?.Dispose();
        }
    }

    static unsafe bool TryReadTextPattern(nint element, int readLimit, out string? text)
    {
        text = null;
        var patternIid = IidIUIAutomationTextPattern;
        nint patternPtr = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)NativeWinRt.Slot(element, 14))(
            element, UIA_TextPatternId, &patternIid, &patternPtr);
        if (hr < 0 || patternPtr == 0) return false;

        using var pattern = new NativeCom(patternPtr);
        nint rangesPtr = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)NativeWinRt.Slot(pattern.Pointer, 5))(
            pattern.Pointer, &rangesPtr);
        if (hr < 0 || rangesPtr == 0) return true;

        using var ranges = new NativeCom(rangesPtr);
        var length = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)NativeWinRt.Slot(ranges.Pointer, 3))(
            ranges.Pointer, &length);
        if (hr < 0 || length <= 0) return true;

        var count = Math.Min(length, MaxSelectionRanges);
        StringBuilder? sb = null;
        string? single = null;
        var remaining = readLimit;

        for (var i = 0; i < count && remaining > 0; i++)
        {
            nint rangePtr = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)NativeWinRt.Slot(ranges.Pointer, 4))(
                ranges.Pointer, i, &rangePtr);
            if (hr < 0 || rangePtr == 0) continue;

            using var range = new NativeCom(rangePtr);
            nint bstr = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)NativeWinRt.Slot(range.Pointer, 12))(
                range.Pointer, remaining, &bstr);
            if (hr < 0 || bstr == 0) continue;

            string? chunk;
            try { chunk = Marshal.PtrToStringBSTR(bstr); }
            finally { Marshal.FreeBSTR(bstr); }

            if (string.IsNullOrEmpty(chunk)) continue;
            remaining -= chunk.Length;
            if (single is null && sb is null)
            {
                single = chunk;
            }
            else
            {
                sb ??= new StringBuilder(single);
                if (sb.Length > 0) sb.Append(Environment.NewLine);
                sb.Append(chunk);
            }
        }

        text = sb is not null ? sb.ToString() : single;
        return true;
    }

    static unsafe bool IsTargetElement(nint element, uint targetPid)
    {
        var pid = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)NativeWinRt.Slot(element, 20))(element, &pid);
        if (hr < 0 || pid <= 0) return false;
        return SelectionReader.IsAcceptableOwnerProcess((uint)pid, targetPid);
    }

    static unsafe bool TryGetControlType(nint element, out int controlType)
    {
        var value = 0;
        var ok = ((delegate* unmanaged[Stdcall]<nint, int*, int>)NativeWinRt.Slot(element, 21))(element, &value) >= 0;
        controlType = value;
        return ok;
    }

    static unsafe bool IsPasswordElement(nint element)
    {
        var isPassword = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)NativeWinRt.Slot(element, 35))(element, &isPassword);
        return hr >= 0 && isPassword != 0;
    }

    static unsafe NativeCom? ElementFromPoint(nint uia, POINT pt)
    {
        nint el = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, POINT, nint*, int>)NativeWinRt.Slot(uia, 7))(uia, pt, &el);
        return hr >= 0 && el != 0 ? new NativeCom(el) : null;
    }

    static unsafe NativeCom? GetFocusedElement(nint uia)
    {
        nint el = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)NativeWinRt.Slot(uia, 8))(uia, &el);
        return hr >= 0 && el != 0 ? new NativeCom(el) : null;
    }

    static unsafe NativeCom? GetControlViewWalker(nint uia)
    {
        nint walker = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)NativeWinRt.Slot(uia, 14))(uia, &walker);
        return hr >= 0 && walker != 0 ? new NativeCom(walker) : null;
    }

    static unsafe NativeCom? GetParentElement(nint walker, nint element)
    {
        nint parent = 0;
        var hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)NativeWinRt.Slot(walker, 3))(walker, element, &parent);
        return hr >= 0 && parent != 0 ? new NativeCom(parent) : null;
    }

    [DllImport("ole32.dll")]
    static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);
}
