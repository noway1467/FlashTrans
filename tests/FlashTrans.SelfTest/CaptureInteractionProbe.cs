using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using FlashTrans.Views;

namespace FlashTrans.SelfTest;

static class CaptureInteractionProbe
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void RunAll(Action<string, Action> step)
    {
        RunLayout(step);
        step("窗口选区：真实工具窗、DWM 可见框和截图入口", WindowPicking);
        step("窗口选区：悬停、单击、空格、小窗平移、边缘调整和手动拖选", WindowInteraction);
        step("取色：多 DPI 原像素、边界及 HEX/RGB 格式", SamplePixels);
        step("文字：真实输入框边缘直接拖动，提交后无需退出文字工具", TextDrag);
        step("取色：真实按钮、鼠标复制、Shift 格式与右键返回", ColorCopy);
        step("标注色板：预设与拖选即生效、HEX 校验、关闭与颜色保存", AnnotationPalette);
    }

    public static void RunLayout(Action<string, Action> step)
    {
        step("窗口选区：多 DPI、负坐标、重叠小窗及四边逐像素导出", WindowEdges);
        step("截图工具栏：底部只够主栏时提前为二级栏留位", ToolbarReservation);
        step("截图工具栏：展开参数、切换工具及全屏选区不越界", ToolbarExpansion);
        step("截图工具栏：窗口缩小及长状态提示后仍完整可见", ToolbarResize);
        step("截图工具栏：深浅主题下尺寸标签避让，100%–200% 布局", ToolbarLabel);
    }

    static void WindowEdges()
    {
        var screen = new RECT { Left = -200, Top = -100, Right = 200, Bottom = 200 };
        var outside = new RECT { Left = 200, Top = 50, Right = 350, Bottom = 150 };
        Check(CaptureOverlay.ClipWindow(outside, screen) is null, "屏外窗口产生了选区");
        var small = new RECT { Left = -199, Top = -99, Right = -194, Bottom = -96 };
        var full = new RECT { Left = -220, Top = -120, Right = 230, Bottom = 225 };
        var shot = Pattern(400, 300);
        foreach (var scale in new[] { 1d, 1.25, 1.5, 1.75, 2, 2.5 })
        {
            var layer = (CaptureSelectionLayer)CaptureOverlay.LayerForShot(shot, new Size(400 / scale, 300 / scale), null);
            layer.WindowBounds = [CaptureOverlay.ClipWindow(small, screen)!.Value, CaptureOverlay.ClipWindow(full, screen)!.Value];
            layer.PreviewWindow(new Point(1 / scale, 1 / scale));
            Check(!layer.WindowPreview.IsEmpty && !layer.HasSelection && layer.Export() is null, "悬停预览提前确认了选区");
            foreach (var (x, y) in new[] { (1, 1), (5, 1), (1, 3), (5, 3) })
            {
                layer.SelectWindow(new Point(x / scale, y / scale));
                var exported = layer.Export();
                Check(exported is { Width: 5, Height: 3 } && exported.Pixels.SequenceEqual(CaptureOverlay.CropPixels(shot, 1, 1, 5, 3)!.Pixels),
                    $"{scale:P0} 小窗边界 {x},{y} 选错或导出像素有误");
            }
            foreach (var (x, y) in new[] { (0, 1), (1, 0), (6, 2), (2, 4), (399, 299) })
            {
                layer.SelectWindow(new Point(x / scale, y / scale));
                Check(layer.Export()!.Pixels.SequenceEqual(shot.Pixels), $"{scale:P0} 外侧像素 {x},{y} 选错窗口或裁剪越界");
            }
        }
    }

    static void WindowPicking()
    {
        var normal = new Window { Left = 65, Top = 65, Width = 380, Height = 230, ShowInTaskbar = false };
        var tiny = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
            ShowInTaskbar = false, Background = Brushes.DodgerBlue, Width = 7, Height = 6, Left = 120, Top = 125 };
        var settings = SettingsService.Instance.Current;
        var auto = settings.CaptureAutoRedact;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        var foreground = Win32.GetForegroundWindow();
        Win32.GetCursorPos(out var cursor);
        try
        {
            settings.CaptureAutoRedact = false;
            normal.Show(); tiny.Owner = normal; tiny.Show(); Pump();
            var handle = new WindowInteropHelper(tiny).Handle;
            Win32.SetWindowLong(handle, Win32.GWL_EXSTYLE, Win32.GetWindowLong(handle, Win32.GWL_EXSTYLE) | Win32.WS_EX_TOOLWINDOW);
            Check(Win32.SetWindowPos(handle, Win32.HWND_TOPMOST, 120, 125, 7, 6, 0), "小工具窗定位失败");
            Pump();
            var screen = ScreenCapture.VirtualScreen();
            var windows = CaptureOverlay.TopLevelWindows(screen);
            Check(Win32.DwmGetWindowBounds(new WindowInteropHelper(normal).Handle, Win32.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var frame, Marshal.SizeOf<RECT>()) == 0 && windows.Contains(CaptureOverlay.ClipWindow(frame, screen)!.Value), "普通窗口没有采用 DWM 边界");
            Check(Win32.GetWindowRect(handle, out var rect) && windows.Contains(CaptureOverlay.ClipWindow(rect, screen)!.Value), "小工具窗被排除");
            CapturedImage? expected = null;
            var center = new POINT { X = rect.Left + 3, Y = rect.Top + 2 };
            Check(Win32.WindowFromPoint(center) == handle, "测试工具窗被其他窗口遮挡");
            Check(Win32.SetCursorPos(center.X, center.Y), "小窗光标定位失败");
            Exception? failure = null;
            timer.Tick += (_, _) =>
            {
                var overlay = Application.Current.Windows.OfType<CaptureOverlay>().FirstOrDefault(w => w.IsVisible);
                if (overlay is null) return;
                timer.Stop();
                try
                {
                    var layer = Field<CaptureSelectionLayer>(overlay, "_layer");
                    // 与同一帧比对，避免窗口打开动画导致两次独立采集的底图不同。
                    var shot = Field<CapturedImage>(overlay, "_shot");
                    expected = CaptureOverlay.CropPixels(shot, rect.Left - screen.Left, rect.Top - screen.Top, 7, 6);
                    Check(!layer.WindowPreview.IsEmpty && !layer.HasSelection, "截图启动时没有预览光标下的窗口");
                    Check(Win32.GetCursorPos(out var actual) && actual.Equals(center),
                        $"截屏中鼠标离开了小窗中心，目标={center.X},{center.Y}，实际={actual.X},{actual.Y}");
                    overlay.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(overlay)!,
                        Environment.TickCount, System.Windows.Input.Key.Space) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Check(layer.HasSelection, "空格没有选中窗口");
                    Call(overlay, "Finish", CaptureAction.Copy);
                }
                catch (Exception ex) { failure = ex; overlay.Close(); }
                finally { if (overlay.IsVisible) overlay.Close(); }
            };
            timer.Start();
            var result = CaptureOverlay.Pick();
            if (failure is not null) throw failure;
            Check(result.Region.Equals(rect) && result.Image is { Width: 7, Height: 6 } && result.Image.Pixels.SequenceEqual(expected!.Pixels),
                $"实际选区 {result.Region.Left},{result.Region.Top} {result.Image?.Width}×{result.Image?.Height} 与 7×6 工具窗不一致");
        }
        finally
        {
            timer.Stop(); tiny.Close(); normal.Close();
            settings.CaptureAutoRedact = auto;
            Win32.SetCursorPos(cursor.X, cursor.Y);
            if (foreground != IntPtr.Zero) Win32.SetForegroundWindow(foreground);
        }
    }

    static void WindowInteraction() => WithWindow((window, layer) =>
    {
        var point = new Point(203, 178);
        layer.WindowBounds = [new RECT { Left = 200, Top = 175, Right = 207, Bottom = 181 }];
        Check(window.IsActive && layer.IsVisible, "测试窗口未就绪");
        Click(layer, new Point(90, 75), right: true);
        MouseAt(layer.PointToScreen(point), 0);
        var bar = Field<Border>(window, "_toolbar");
        Check(!layer.WindowPreview.IsEmpty && !bar.IsVisible && !layer.HasSelection,
            $"悬停点={Mouse.GetPosition(layer)}，预览={layer.WindowPreview}，选区={layer.Selection}，工具栏={bar.IsVisible}");
        Preview(window, "window-hover.png");
        Key(0x20, true); Key(0x20, false);
        Check(layer.Export() is { Width: 7, Height: 6 }, "空格选区错误");
        Drag(layer, point, new Vector(50, 30));
        Check(layer.Export() is { Width: 7, Height: 6 } && Math.Abs(layer.Selection.Left - 250) < 1,
            "小窗中心被边角把手抢占，平移改变了尺寸");
        Drag(layer, new Point(257, 208), new Vector(21, 0));
        Check(Math.Abs(layer.Selection.Width - 28) < 1 && Math.Abs(layer.Selection.Left - 250) < 1,
            "拖动小窗右边缘时误改了左边界");
        Click(layer, new Point(90, 75), right: true);
        Drag(layer, point, new Vector(200, 100));
        Check(Math.Abs(layer.Selection.Width - 200) <= 1 && Math.Abs(layer.Selection.Height - 100) <= 1,
            "手动框选被自动吸附截断");
        Click(layer, new Point(90, 75), right: true);
        Check(!layer.HasSelection, "右键没有退出手动选区");
        MouseAt(layer.PointToScreen(point), 0);
        Check(!layer.WindowPreview.IsEmpty, $"再次移入小窗后没有预览，实际位置={Mouse.GetPosition(layer)}");
        Point? down = null, up = null;
        layer.PreviewMouseLeftButtonDown += (_, e) => down = e.GetPosition(layer);
        layer.PreviewMouseLeftButtonUp += (_, e) => up = e.GetPosition(layer);
        Click(layer, point);
        Check(layer.Export() is { Width: 7, Height: 6 } && bar.IsVisible,
            $"单击未选中小窗，按下={down}，松开={up}，预览={layer.WindowPreview}，选区={layer.Selection}，工具栏={bar.IsVisible}");
        Preview(window, "window-selected.png");
    });

    static void WithLayoutWindow(Action<CaptureOverlay, CaptureSelectionLayer, Canvas, Border> run)
    {
        var settings = SettingsService.Instance.Current;
        var auto = settings.CaptureAutoRedact;
        CaptureOverlay? window = null;
        try
        {
            settings.CaptureAutoRedact = false;
            window = new CaptureOverlay(Pattern(1280, 720), default)
            {
                Width = 1280, Height = 720, Left = 0, Top = 0, ShowActivated = false,
            };
            window.Show(); window.UpdateLayout();
            var layer = Field<CaptureSelectionLayer>(window, "_layer");
            SetSelection(window, layer, new Rect(40, 160, 700, 240));
            run(window, layer, Field<Canvas>(window, "_canvas"), Field<Border>(window, "_toolbar"));
        }
        finally
        {
            window?.Close();
            settings.CaptureAutoRedact = auto;
        }
    }

    static void SetSelection(CaptureOverlay window, CaptureSelectionLayer layer, Rect selection)
    {
        layer.PresetSelection(selection);
        Call(window, "OnSelectionChanged");
        window.UpdateLayout();
    }

    static void CheckToolbarVisible(Canvas canvas, Border toolbar)
    {
        var bounds = toolbar.TransformToAncestor(canvas).TransformBounds(new Rect(toolbar.RenderSize));
        Check(bounds.Left >= -.1 && bounds.Top >= -.1
            && bounds.Right <= canvas.ActualWidth + .1 && bounds.Bottom <= canvas.ActualHeight + .1,
            $"工具栏越界：{bounds}，画布={canvas.RenderSize}");
    }

    static void ToolbarReservation() => WithLayoutWindow((window, layer, canvas, bar) =>
    {
        var collapsedHeight = bar.ActualHeight;
        SetSelection(window, layer, new Rect(40, 160, 700, canvas.ActualHeight - collapsedHeight - 12 - 160));
        Preview(window, "toolbar-reserved.png");
        Check(Canvas.GetTop(bar) + bar.ActualHeight < layer.Selection.Top,
            "底部只够一行时仍将主栏放在下方，没有提前为二级栏留位");
        var top = Canvas.GetTop(bar);
        Call(window, "ToggleTool", CaptureTool.Rect);
        window.UpdateLayout();
        CheckToolbarVisible(canvas, bar);
        Check(Math.Abs(Canvas.GetTop(bar) - top) < .1, "展开二级栏时主栏跳动，没有使用预留空间");
        Check(Canvas.GetTop(bar) + bar.ActualHeight <= layer.Selection.Top - 7.9, "二级栏覆盖选区上边缘");
        Preview(window, "toolbar-expanded-above.png");
    });

    static void ToolbarExpansion() => WithLayoutWindow((window, layer, canvas, bar) =>
    {
        var collapsedHeight = bar.ActualHeight;
        SetSelection(window, layer, new Rect(40, 160, 700, canvas.ActualHeight - collapsedHeight - 12 - 160));
        foreach (var tool in new[] { CaptureTool.Rect, CaptureTool.Text, CaptureTool.Mosaic, CaptureTool.Redact, CaptureTool.Pen })
        {
            Call(window, "ToggleTool", tool);
            window.UpdateLayout();
            CheckToolbarVisible(canvas, bar);
            Check(Canvas.GetTop(bar) + bar.ActualHeight <= layer.Selection.Top - 7.9,
                $"切换到 {tool} 后工具栏未完整放在选区上方");
        }
        layer.SelectAll(); window.UpdateLayout();
        CheckToolbarVisible(canvas, bar);
        Preview(window, "toolbar-fullscreen.png");
        SetSelection(window, layer, new Rect(40, 5, 700, 100));
        Check(Canvas.GetTop(bar) > layer.Selection.Bottom, "顶部选区没有优先向下摆放工具栏");
        CheckToolbarVisible(canvas, bar);
    });

    static void ToolbarResize() => WithLayoutWindow((window, layer, canvas, bar) =>
    {
        Call(window, "ToggleTool", CaptureTool.Text);
        window.UpdateLayout();
        SetSelection(window, layer, new Rect(10, 150, 600, 280));
        window.Width = 640;
        window.Height = 500;
        window.UpdateLayout();
        CheckToolbarVisible(canvas, bar);
        Call(window, "RedactionMessage", "本地检测完成，请检查遮挡结果。Check the selected area before exporting. "
            + string.Concat(Enumerable.Repeat("长提示需要换行显示。", 8)));
        window.UpdateLayout();
        CheckToolbarVisible(canvas, bar);
        foreach (var row in new[] { Field<Panel>(window, "_actionRow"), Field<Panel>(window, "_styleRow") })
            foreach (FrameworkElement child in row.Children)
            {
                var bounds = child.TransformToAncestor(canvas).TransformBounds(new Rect(child.RenderSize));
                Check(bounds.Right <= canvas.ActualWidth + .1 && bounds.Bottom <= canvas.ActualHeight + .1,
                    "窄屏换行后按钮超出画布");
            }
        Preview(window, "toolbar-narrow-status.png");
    });

    static void ToolbarLabel()
    {
        try
        {
            foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
            {
                ThemeService.ApplyTheme(theme);
                WithLayoutWindow((window, layer, canvas, bar) =>
                {
                    foreach (var scale in new[] { 1d, 1.25, 1.5, 2 })
                    {
                        window.Width = 1280 / scale;
                        window.Height = 720 / scale;
                        window.UpdateLayout();
                        SetSelection(window, layer, new Rect(20, 150, canvas.ActualWidth - 40,
                            canvas.ActualHeight - 200));
                        foreach (var tool in new[] { CaptureTool.None, CaptureTool.Text, CaptureTool.Rect })
                        {
                            layer.Tool = tool;
                            Call(window, "SyncToolbar");
                            window.UpdateLayout();
                            CheckToolbarVisible(canvas, bar);
                            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1280, 720,
                                96 * scale, 96 * scale, PixelFormats.Pbgra32);
                            bitmap.Render(canvas);
                            Check(!layer.SizeLabelBounds.IsEmpty && !layer.SizeLabelBounds.IntersectsWith(layer.ToolbarBounds)
                                && new Rect(canvas.RenderSize).Contains(layer.SizeLabelBounds),
                                $"{theme} / {scale:P0} / {tool} 的尺寸标签被工具栏遮挡或越界");
                        }
                        if (scale == 1) Preview(window, $"toolbar-label-{theme}.png");
                    }
                });
            }
        }
        finally { ThemeService.ApplyTheme(AppTheme.Dark); }
    }

    static CapturedImage Pattern(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 4;
                pixels[offset] = (byte)x;
                pixels[offset + 1] = (byte)y;
                pixels[offset + 2] = 0xA5;
                pixels[offset + 3] = 255;
            }
        return new CapturedImage(width, height, pixels);
    }

    static void SamplePixels()
    {
        foreach (var scale in new[] { 1d, 1.25, 1.5, 2 })
        {
            var layer = (CaptureSelectionLayer)CaptureOverlay.LayerForShot(Pattern(400, 300),
                new Size(400 / scale, 300 / scale), new Rect(10, 10, 80, 80));
            layer.AddAnnotation(new RedactionAnnotation { Bounds = new Rect(10, 10, 80, 80) });
            foreach (var (x, y) in new[] { (0, 0), (21, 41), (399, 299) })
            {
                Check(layer.TrySampleColor(new Point((x + .1) / scale, (y + .1) / scale), out var color, out var pixel), "取色返回空");
                Check(pixel == new Point(x, y) && color == Color.FromRgb(0xA5, (byte)y, (byte)x), "DPI 坐标或 BGRA 通道错误");
            }
            Check(!layer.TrySampleColor(new Point(-1, 0), out _, out _)
                && !layer.TrySampleColor(new Point(layer.ActualWidth, 0), out _, out _), "越界取色没有拒绝");
        }
        var sample = Color.FromRgb(1, 15, 255);
        Check(CaptureOverlay.FormatSampledColor(sample, false) == "#010FFF", "HEX 大写及补零错误");
        Check(CaptureOverlay.FormatSampledColor(sample, true) == "rgb(1, 15, 255)", "RGB 格式错误");
        Check(CaptureOverlay.IsTextFrameEdge(new Point(2, 20), new Size(100, 40)), "编辑框边缘不可拖");
        Check(!CaptureOverlay.IsTextFrameEdge(new Point(50, 20), new Size(100, 40)), "输入区被当作移动区");
    }

    static void WithWindow(Action<CaptureOverlay, CaptureSelectionLayer> run)
    {
        var settings = SettingsService.Instance.Current;
        var auto = settings.CaptureAutoRedact;
        var size = settings.CaptureFontSize;
        Win32.GetCursorPos(out var cursor);
        CaptureOverlay? window = null;
        try
        {
            settings.CaptureAutoRedact = false;
            settings.CaptureFontSize = 24;
            window = new CaptureOverlay(Pattern(900, 500), default)
            {
                Width = 900, Height = 500, Left = 20, Top = 20,
            };
            window.Deactivated += (_, _) =>
            {
                var foreground = Win32.GetForegroundWindow();
                Win32.GetWindowThreadProcessId(foreground, out var pid);
                Console.WriteLine($"       测试蒙层失去前台：PID={pid}，当前={Environment.ProcessId}");
            };
            window.Show(); window.UpdateLayout();
            window.Activate(); window.Focus();
            var layer = Field<CaptureSelectionLayer>(window, "_layer");
            layer.PresetSelection(new Rect(30, 30, 700, 270));
            Call(window, "OnSelectionChanged");
            Pump();
            Check(window.IsActive, "测试窗口未获得前台，不能开始真实鼠标验证");
            run(window, layer);
        }
        finally
        {
            window?.Close();
            settings.CaptureAutoRedact = auto;
            settings.CaptureFontSize = size;
            Win32.SetCursorPos(cursor.X, cursor.Y);
            Pump();
        }
    }

    static void TextDrag() => WithWindow((window, layer) =>
    {
        Call(window, "ToggleTool", CaptureTool.Text);
        Click(layer, new Point(90, 75));
        var box = Field<TextBox>(window, "_textBox");
        box.Text = "移动文字 Drag me";
        box.CaretIndex = 3;
        Pump();
        var frame = Field<Border>(window, "_textFrame");
        var start = new Point(Canvas.GetLeft(frame), Canvas.GetTop(frame));
        Drag(frame, new Point(2, frame.ActualHeight / 2), new Vector(70, 40));
        if (Math.Abs(Canvas.GetLeft(frame) - start.X - 70) >= 1)
            Preview(window, "text-drag-failure.png");
        Check(Math.Abs(Canvas.GetLeft(frame) - start.X - 70) < 1
            && Math.Abs(Canvas.GetTop(frame) - start.Y - 40) < 1,
            $"编辑框位移错误：起点={start}，终点={Canvas.GetLeft(frame)},{Canvas.GetTop(frame)}，活动={window.IsActive}，可见={window.IsVisible}");
        Check(ReferenceEquals(box, Field<TextBox>(window, "_textBox")) && box.IsKeyboardFocusWithin
            && box.Text == "移动文字 Drag me" && box.CaretIndex == 3,
            $"拖动丢失编辑状态：焦点={box.IsKeyboardFocusWithin}，光标={box.CaretIndex}，活动={window.IsActive}，可见={window.IsVisible}");
        Check(layer.AnnotationCount == 0 && layer.Tool == CaptureTool.Text, "拖动不应提交或切换工具");
        Preview(window, "text-drag.png");
        var moved = new Point(Canvas.GetLeft(frame), Canvas.GetTop(frame));
        Drag(box, new Point(10, box.ActualHeight / 2), new Vector(25, 0));
        Check(new Point(Canvas.GetLeft(frame), Canvas.GetTop(frame)) == moved, "框内选字错误地移动了文字框");

        Call(window, "CommitTextInput");
        var text = layer.Items.OfType<TextAnnotation>().Single();
        var at = text.At;
        Check((at - (moved + new Vector(6, 6))).Length < .1, "提交文字没有使用拖动后的坐标");
        var hit = new Point(text.Extent.Left + text.Extent.Width / 2, text.Extent.Top + text.Extent.Height / 2);
        Drag(layer, hit, new Vector(60, 30));
        Check((text.At - at - new Vector(60, 30)).Length < 1, "文字工具仍选中时不能拖动已有标注");
        Check(layer.AnnotationCount == 1 && Field<TextBox?>(window, "_textBox") is null, "拖动已有文字误建了输入框");
        Check(Mouse.Captured is null, "拖动后没有释放鼠标捕获");
    });

    static void ColorCopy()
    {
        using var clipboard = ClipboardSnapshot.Capture();
        uint sequence = 0;
        try
        {
            WithWindow((window, layer) =>
            {
                var row = Field<Panel>(window, "_actionRow");
                var button = row.Children.OfType<Button>().Single(b => b.ToolTip?.ToString()?.StartsWith("原图取色") == true);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(layer.Tool == CaptureTool.ColorPicker, "按钮没有开启取色模式");
                var at = new Point(100, 100);
                layer.TrySampleColor(at, out var expected, out _);
                Click(layer, at);
                sequence = Win32.GetClipboardSequenceNumber();
                Check(Clipboard.GetText() == CaptureOverlay.FormatSampledColor(expected, false), "真实单击没有复制原像素 HEX");
                Key(0x10, true);
                try
                {
                    Check((Keyboard.Modifiers & ModifierKeys.Shift) != 0, "测试 Shift 按下未送达活动窗口");
                    Click(layer, at);
                }
                finally { Key(0x10, false); }
                sequence = Win32.GetClipboardSequenceNumber();
                Check(Clipboard.GetText() == CaptureOverlay.FormatSampledColor(expected, true), "Shift+单击没有复制 RGB");
                Preview(window, "color-picker.png");
                var selection = layer.Selection;
                Click(layer, at, right: true);
                Check(layer.Tool == CaptureTool.None && layer.Selection == selection && layer.AnnotationCount == 0,
                    "右键退出取色改变了选区或标注");
                Check(Field<Border>(window, "_colorPreview").Visibility == Visibility.Collapsed, "退出取色后提示未隐藏");
            });
        }
        finally { if (sequence != 0) clipboard.Restore(sequence); }
    }

    static void AnnotationPalette()
    {
        var settings = SettingsService.Instance.Current;
        var oldColor = settings.CapturePenColor;
        try
        {
            WithWindow((window, layer) =>
            {
                Call(window, "ToggleTool", CaptureTool.Text);
                Click(layer, new Point(90, 75));
                var editor = Field<TextBox>(window, "_textBox");
                editor.Text = "自选颜色 Color";
                var button = Field<Panel>(window, "_actionRow").Children.OfType<Button>()
                    .Single(b => b.Name == "AnnotationColorButton");
                AnnotationColorPalette Open()
                {
                    Click(button, new Point(button.ActualWidth / 2, button.ActualHeight / 2));
                    var popup = Field<System.Windows.Controls.Primitives.Popup>(window, "_colorPalette");
                    Check(popup.IsOpen && window.IsActive && window.IsVisible, "打开色板导致截图退出或未显示");
                    return (AnnotationColorPalette)popup.Child;
                }
                var panel = Open();
                var preset = ((StackPanel)panel.Child).Children.OfType<System.Windows.Controls.Primitives.UniformGrid>()
                    .Single().Children.OfType<Button>().Single(b => b.ToolTip is "#34C759");
                var clicks = 0;
                preset.Click += (_, _) => clicks++;
                // 透明 Popup 刚打开时仍由 PopupRoot 捕获鼠标，等色块实际命中后再按下。
                var center = new Point(preset.ActualWidth / 2, preset.ActualHeight / 2);
                MouseAt(preset.PointToScreen(center), 0);
                var until = Environment.TickCount64 + 1500;
                while (!preset.IsMouseOver && Environment.TickCount64 < until) Pump();
                Check(preset.IsMouseOver, "色板打开后鼠标未命中预设颜色按钮");
                Click(preset, center);
                Check(settings.CapturePenColor == "#34C759"
                    && !Field<System.Windows.Controls.Primitives.Popup>(window, "_colorPalette").IsOpen,
                    $"预设颜色单击后没有直接选取并关闭色板：点击={clicks}，颜色={settings.CapturePenColor}，"
                    + $"色板={Field<System.Windows.Controls.Primitives.Popup>(window, "_colorPalette").IsOpen}，"
                    + $"大小={preset.RenderSize}，鼠标={Mouse.GetPosition(preset)}，命中={Mouse.DirectlyOver?.GetType().Name}");
                panel = Open();
                var hex = Field<TextBox>(panel, "_hex");
                var surface = Field<Grid>(panel, "_surface");
                Drag(surface, new Point(20, 20), new Vector(70, 30));
                Check(AnnotationColorPalette.TryParseHex(hex.Text, out _) && hex.Text != oldColor,
                    $"拖选没有更新颜色：原色={oldColor}，当前={hex.Text}，色板={surface.RenderSize}，"
                    + $"光标={Mouse.GetPosition(surface)}，命中={Mouse.DirectlyOver?.GetType().Name}");
                Check(settings.CapturePenColor == hex.Text
                    && !Field<System.Windows.Controls.Primitives.Popup>(window, "_colorPalette").IsOpen,
                    "拖选松手后没有直接生效并关闭色板");
                panel = Open();
                hex = Field<TextBox>(panel, "_hex");
                var beforeInvalid = settings.CapturePenColor;
                hex.Text = "#bad";
                Key(0x0D, true); Key(0x0D, false);
                Check(Field<System.Windows.Controls.Primitives.Popup>(window, "_colorPalette").IsOpen
                    && settings.CapturePenColor == beforeInvalid, "非法颜色仍被应用");
                hex.Text = "#18a7b5";
                Check(settings.CapturePenColor == "#18A7B5", "完整 HEX 输入未直接生效");
                PreviewPalette(panel);
                Key(0x1B, true); Key(0x1B, false);
                var expected = Color.FromRgb(0x18, 0xA7, 0xB5);
                Check(layer.PenColor == expected && ((SolidColorBrush)editor.Foreground).Color == expected
                    && editor.IsKeyboardFocusWithin && layer.AnnotationCount == 0, "文字编辑换色或焦点恢复失败");
                Call(window, "CommitTextInput");
                Check(layer.Items.OfType<TextAnnotation>().Single().Color == expected, "文字提交后颜色丢失");

                var rectangle = new RectAnnotation { Bounds = new Rect(300, 100, 120, 80), Color = Colors.Red };
                layer.AddAnnotation(rectangle);
                panel = Open();
                Field<TextBox>(panel, "_hex").Text = "#2367DE";
                Key(0x0D, true); Key(0x0D, false);
                Check(window.IsVisible && rectangle.Color == Color.FromRgb(0x23, 0x67, 0xDE), "色板回车误导出或未改变图形");
                panel = Open();
                Field<TextBox>(panel, "_hex").Text = "#ABCDEF";
                Key(0x1B, true); Key(0x1B, false);
                Check(window.IsVisible && !Field<System.Windows.Controls.Primitives.Popup>(window, "_colorPalette").IsOpen
                    && settings.CapturePenColor == "#ABCDEF" && layer.Selection == new Rect(30, 30, 700, 270), "Esc 关闭回滚了已选颜色或破坏选区");
                SettingsService.Instance.Load();
                Check(SettingsService.Instance.Current.CapturePenColor == "#ABCDEF", "自选颜色没有保存到磁盘");
                // 恢复原实例供 WithWindow 的 finally 还原测试开关。
                SettingsService.Instance.Apply(settings);
            });
        }
        finally { settings.CapturePenColor = oldColor; SettingsService.Instance.Apply(settings); }
    }

    static void PreviewPalette(AnnotationColorPalette panel)
    {
        if (Environment.GetEnvironmentVariable("FLASHTRANS_CAPTURE_PREVIEW") is not { Length: > 0 } dir) return;
        panel.UpdateLayout(); Pump();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight,
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(panel);
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(System.IO.Path.Combine(dir, "annotation-palette.png"));
        png.Save(stream);
    }

    static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Private)!.GetValue(target)!;
    static void Call(object target, string name, params object[] args) => target.GetType().GetMethod(name, Private)!.Invoke(target, args);
    static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    static void Preview(CaptureOverlay window, string name)
    {
        if (Environment.GetEnvironmentVariable("FLASHTRANS_CAPTURE_PREVIEW") is not { Length: > 0 } dir) return;
        var canvas = Field<Canvas>(window, "_canvas");
        canvas.UpdateLayout();
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)canvas.ActualWidth, (int)canvas.ActualHeight,
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        new CapturedImage(bitmap.PixelWidth, bitmap.PixelHeight, pixels).SavePng(System.IO.Path.Combine(dir, name));
    }

    static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
    }

    static void MouseAt(Point screen, uint flags)
    {
        // 位置和按键放进同一条原生输入，避免 SetCursorPos 与按下之间的等待发生鼠标漂移。
        var desktop = ScreenCapture.VirtualScreen();
        var input = new INPUT { type = Win32.INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT
        {
            dx = (int)Math.Floor((screen.X - desktop.Left + .5) * 65536 / (desktop.Right - desktop.Left)),
            dy = (int)Math.Floor((screen.Y - desktop.Top + .5) * 65536 / (desktop.Bottom - desktop.Top)),
            dwFlags = flags | 0x0001 | 0x8000 | 0x4000,
        } } };
        Check(Win32.SendInput(1, [input], Marshal.SizeOf<INPUT>()) == 1, "鼠标测试输入被系统拒绝");
        Pump();
    }

    static void Key(ushort key, bool down)
    {
        var input = new INPUT { type = Win32.INPUT_KEYBOARD,
            u = new InputUnion { ki = new KEYBDINPUT { wVk = key, dwFlags = down ? 0 : Win32.KEYEVENTF_KEYUP } } };
        Check(Win32.SendInput(1, [input], Marshal.SizeOf<INPUT>()) == 1, "键盘测试输入被系统拒绝");
        Pump();
    }

    static void Click(UIElement element, Point at, bool right = false)
    {
        var screen = element.PointToScreen(at);
        try { MouseAt(screen, right ? 0x0008u : 0x0002u); }
        finally { MouseAt(screen, right ? 0x0010u : 0x0004u); }
    }

    static void Drag(UIElement element, Point at, Vector delta)
    {
        var start = element.PointToScreen(at);
        var target = element.PointToScreen(at + delta);
        try
        {
            MouseAt(start, 0x0002);
            MouseAt(target, 0);
        }
        finally { MouseAt(target, 0x0004); }
    }
}
