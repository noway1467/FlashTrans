using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using FlashTrans.Views;

namespace FlashTrans.SelfTest;

static class M3Probe
{
    internal static void RunAll(Action<string, Action> step)
    {
        step("M3：OCR 文本框空间聚类与段落合并（分栏/标题/按钮不误并）", ParagraphClustering);
        step("M3：背景底色采样、对比度字色与本地原位渲染溢出保护", BackgroundAndOverlayRendering);
        step("M3：双视图一键切换（零重复请求）、缩放对照与转贴图流转", DualViewWindowAndPinFlow);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void ParagraphClustering()
    {
        var regions = new OcrTextRegion[]
        {
            // 左栏 3 行连续段落（含断词连字符）
            new("Local image trans-", new Rect(40, 100, 220, 22)),
            new("lation keeps layout", new Rect(42, 128, 215, 22)),
            new("clean and readable.", new Rect(40, 156, 180, 22)),
            // 右栏同高度独立段落（不应与左栏横向合并）
            new("Right column note", new Rect(420, 100, 200, 22)),
            new("stays separate.", new Rect(420, 128, 170, 22)),
            // 顶部大字号标题（字号差距大，不应并入下方正文）
            new("Settings", new Rect(40, 32, 180, 44)),
            // 底部独立按钮（纵向间距大，不应并入左栏正文）
            new("Apply", new Rect(40, 240, 80, 22)),
        };

        var blocks = ImageOverlayTranslator.ClusterParagraphs(regions, 800, 400);
        Check(blocks.Count == 4, $"聚类段落数量应为 4，实际为 {blocks.Count}：" + string.Join(" | ", blocks.Select(b => b.SourceText)));
        Check(blocks.Any(b => b.SourceText == "Settings"), "标题未独立保留");
        Check(blocks.Any(b => b.SourceText == "Local image translation keeps layout clean and readable."),
            "三行连续段落未正确合并或断词处理错误：" + string.Join(" | ", blocks.Select(b => b.SourceText)));
        Check(blocks.Any(b => b.SourceText == "Right column note stays separate."), "右栏未独立成段");
        Check(blocks.Any(b => b.SourceText == "Apply"), "独立按钮被误合并");
    }

    static CapturedImage BuildSampleUiScreenshot()
    {
        const int w = 780, h = 440;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // 上半部分：浅色卡片
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(244, 246, 250)), null, new Rect(0, 0, w, 220));
            var titleType = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var bodyType = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

            dc.DrawText(new FormattedText("Quick Overlay Translation", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, titleType, 28, new SolidColorBrush(Color.FromRgb(25, 30, 42)), 1), new Point(36, 28));
            dc.DrawText(new FormattedText(
                "Capture any interface or document screenshot and read\ntranslated text directly in place without losing context.",
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bodyType, 18,
                new SolidColorBrush(Color.FromRgb(55, 65, 81)), 1), new Point(36, 86));

            // 下半部分：深色卡片
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(28, 33, 44)), null, new Rect(0, 220, w, 220));
            dc.DrawText(new FormattedText("Dark Mode Surface", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, titleType, 26, Brushes.White, 1), new Point(36, 248));
            dc.DrawText(new FormattedText(
                "Background sampling adapts patch color and contrast automatically\nso dark panels remain clean and comfortable to read.",
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, bodyType, 18,
                new SolidColorBrush(Color.FromRgb(220, 226, 238)), 1), new Point(36, 304));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var pixels = new byte[w * h * 4];
        rtb.CopyPixels(pixels, w * 4, 0);
        return new CapturedImage(w, h, pixels);
    }

    static void BackgroundAndOverlayRendering()
    {
        var source = BuildSampleUiScreenshot();

        var lightRect = new Rect(36, 28, 360, 36);
        var (lightBg, lightFg, _) = ImageOverlayTranslator.SampleBlockColors(source, lightRect);
        Check(lightBg.R > 225 && lightBg.G > 225 && lightBg.B > 225, $"浅色背景采样偏差：{lightBg}");
        Check(lightFg.R < 40 && lightFg.G < 40 && lightFg.B < 40, $"浅色背景未匹配深色文字：{lightFg}");

        var darkRect = new Rect(36, 248, 280, 34);
        var (darkBg, darkFg, _) = ImageOverlayTranslator.SampleBlockColors(source, darkRect);
        Check(darkBg.R < 55 && darkBg.G < 60 && darkBg.B < 70, $"深色背景采样偏差：{darkBg}");
        Check(darkFg.R > 220 && darkFg.G > 220 && darkFg.B > 220, $"深色背景未匹配浅色文字：{darkFg}");

        var blocks = new TranslatedImageBlock[]
        {
            new("Quick Overlay Translation", "快捷原位覆层翻译", lightRect, 30),
            new("Capture any interface...", "截取任意外文界面或文档截图，在原位直接阅读译文而不丢失上下文。", new Rect(36, 86, 520, 56), 22),
            new("Dark Mode Surface", "深色界面自适应底块", darkRect, 28),
            // 极端窄框长文溢出保护测试
            new("Short", "这是一段故意超长用于验证溢出裁剪保护绝不越界覆盖相邻区域的测试译文内容", new Rect(600, 26, 130, 26), 20),
        };

        var rendered = ImageOverlayTranslator.RenderOverlay(source, blocks);
        Check(rendered.Width == source.Width && rendered.Height == source.Height && rendered.Pixels.Length == source.Pixels.Length,
            "覆层渲染后图像尺寸不一致");

        // 未被文本块覆盖的右下角背景像素必须保持完全不变。
        var intactOffset = (420 * source.Width + 740) * 4;
        Check(rendered.Pixels[intactOffset] == source.Pixels[intactOffset]
            && rendered.Pixels[intactOffset + 1] == source.Pixels[intactOffset + 1]
            && rendered.Pixels[intactOffset + 2] == source.Pixels[intactOffset + 2],
            "非文本区域像素被意外改动");

        // 覆盖区域内确实重绘了新像素。
        var changed = 0;
        for (var y = 28; y < 64; y++)
            for (var x = 36; x < 390; x++)
            {
                var off = (y * source.Width + x) * 4;
                if (rendered.Pixels[off] != source.Pixels[off]
                    || rendered.Pixels[off + 1] != source.Pixels[off + 1]
                    || rendered.Pixels[off + 2] != source.Pixels[off + 2])
                    changed++;
            }
        Check(changed > 200, "原位译文未绘制到目标区域：" + changed);
    }

    static void DualViewWindowAndPinFlow()
    {
        var settings = SettingsService.Instance.Current;
        var oldView = settings.OcrTranslateView;
        var source = BuildSampleUiScreenshot();

        // 1. 使用真实本机 OCR 引擎抽取带坐标的聚合段落块。
        var blocks = OcrService.RecognizeBlocksAsync(source, "en").GetAwaiter().GetResult();
        Check(blocks.Count >= 2, $"本机 OCR 未识别到足够段落块：{blocks.Count}");

        var retranslateCalls = 0;
        CapturedImage? copiedImg = null;
        CapturedImage? savedImg = null;
        string? copiedText = null;
        PinnedShotWindow? pinned = null;

        try
        {
            settings.OcrTranslateView = OcrTranslateViewMode.Overlay;
            var win = OcrResultWindow.CreateImageTranslate(source, new RECT { Left = 80, Top = 80, Right = 80 + source.Width, Bottom = 80 + source.Height });
            win.ShowActivated = false;
            win.ShowInTaskbar = false;
            win.CopyOverlayImage += img => copiedImg = img;
            win.SaveOverlayImage += img => savedImg = img;
            win.CopyTranslatedText += t => copiedText = t;
            win.PinOverlayImage += (img, r) =>
            {
                pinned = new PinnedShotWindow(img, r) { ShowActivated = false };
                pinned.Show();
            };
            win.RetranslateRequested += (b, _, target, _) =>
            {
                retranslateCalls++;
                var list = b.Select((item, idx) => $"[译文 {idx + 1}] {item.SourceText}").ToArray();
                return Task.FromResult<(IReadOnlyList<string>?, string, string, string?)>((list, target ?? "zh-CN", "离线自测源", null));
            };

            try
            {
                win.Show();
                win.UpdateLayout();
                Check(win.SetRecognizedBlocks(blocks), "设置识别块失败");
                var translated = blocks.Select((b, i) => new TranslatedImageBlock(
                    b.SourceText, $"段落{i + 1}中文译文", b.Bounds, b.LineHeight)).ToArray();
                Check(win.SetOverlayTranslation(translated, "zh-CN", "离线自测源", 42), "设置覆层译文失败");
                Check(win.RenderedOverlayImage is not null, "未生成覆层译图");

                // 2. 双视图切换：零重复翻译请求，并持久化偏好。
                var beforeSwitch = retranslateCalls;
                win.SetViewMode(OcrTranslateViewMode.Text, persist: true);
                Check(win.ActiveViewMode == OcrTranslateViewMode.Text && settings.OcrTranslateView == OcrTranslateViewMode.Text,
                    "切换至文本对照视图失败或未记住偏好");
                win.SetViewMode(OcrTranslateViewMode.Overlay, persist: true);
                Check(win.ActiveViewMode == OcrTranslateViewMode.Overlay && settings.OcrTranslateView == OcrTranslateViewMode.Overlay,
                    "切回原图覆层视图失败");
                Check(retranslateCalls == beforeSwitch, $"双视图切换触发了重复请求：{retranslateCalls - beforeSwitch}");

                // 3. 缩放、原图对照切换。
                var baseZoom = win.OverlayZoom;
                win.ZoomBy(1.5);
                Check(win.OverlayZoom > baseZoom * 1.2, "缩放未生效");
                win.FitOverlayToViewport();
                win.SetShowingOriginal(true);
                Check(win.IsShowingOriginal && win.OverlayBannerText.Contains("原图对照"), "按住看原图未切换");
                win.SetShowingOriginal(false);
                Check(!win.IsShowingOriginal, "松开未恢复译图");

                // 4. 切换目标语言/源时复用已有 OCR 结果重译，且只发 1 次翻译请求。
                var task = win.RetranslateAsync();
                Pump(task);
                Check(retranslateCalls == 1 && win.FullTranslatedText.Contains("[译文 1]"),
                    "切换重译未正确更新译文：" + win.FullTranslatedText);

                // 5. 复制译图、保存图片、复制纯文本译文、一键转屏幕贴图。
                Invoke(win, "FireCopyOverlayImage");
                Invoke(win, "FireSaveOverlayImage");
                Invoke(win, "FireCopyTranslatedText");
                Invoke(win, "FirePinOverlayImage");
                Check(copiedImg is not null && savedImg is not null && !string.IsNullOrWhiteSpace(copiedText),
                    "复制译图/保存图片/复制纯文本回调未触发");
                Check(pinned is { IsVisible: true }, "一键转屏幕贴图未弹出 PinnedShotWindow");
            }
            finally
            {
                pinned?.Destroy();
                win.Close();
                Drain();
            }

            // 6. 验证新开窗口记住上次视图偏好（Text）。
            settings.OcrTranslateView = OcrTranslateViewMode.Text;
            var second = OcrResultWindow.CreateImageTranslate(source);
            try { Check(second.ActiveViewMode == OcrTranslateViewMode.Text, "新窗口未沿用上次记住的视图偏好"); }
            finally { second.Close(); Drain(); }
        }
        finally
        {
            settings.OcrTranslateView = oldView;
            SettingsService.Instance.Save();
        }
    }

    internal static void RenderPreview(string directory)
    {
        directory = Path.GetFullPath(directory);
        if (!directory.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("预览仅允许写入系统临时目录");
        Directory.CreateDirectory(directory);
        var source = BuildSampleUiScreenshot();
        var blocks = new TranslatedImageBlock[]
        {
            new("Quick Overlay Translation", "快捷原位覆层翻译", new Rect(36, 28, 360, 36), 30),
            new("Capture any interface or document screenshot and read translated text directly in place without losing context.",
                "截取任意外文界面或文档截图，在原位直接阅读译文，完整保留原始视觉上下文。", new Rect(36, 86, 560, 56), 22),
            new("Dark Mode Surface", "深色界面自适应底块", new Rect(36, 248, 280, 34), 28),
            new("Background sampling adapts patch color and contrast automatically so dark panels remain clean and comfortable to read.",
                "外围像素采样自动适配底块色彩与高对比度字色，深色界面同样干净舒适易读。", new Rect(36, 304, 610, 56), 22),
        };
        var oldView = SettingsService.Instance.Current.OcrTranslateView;
        try
        {
            foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
            {
                ThemeService.ApplyTheme(theme);
                var win = OcrResultWindow.CreateImageTranslate(source);
                win.ShowActivated = false;
                win.ShowInTaskbar = false;
                try
                {
                    win.Show();
                    win.SetRecognizedBlocks(blocks.Select(b => new ImageTextBlock(b.SourceText, b.Bounds, b.LineHeight)).ToArray());
                    win.SetOverlayTranslation(blocks, "zh-CN", "谷歌翻译（免费）", 128);
                    win.SetViewMode(OcrTranslateViewMode.Overlay, persist: false);
                    win.FitOverlayToViewport();
                    win.UpdateLayout();
                    Drain();
                    SaveWindowPng(win, Path.Combine(directory, $"m3-overlay-{theme}.png"));

                    win.SetViewMode(OcrTranslateViewMode.Text, persist: false);
                    win.UpdateLayout();
                    Drain();
                    SaveWindowPng(win, Path.Combine(directory, $"m3-text-{theme}.png"));
                }
                finally { win.Close(); Drain(); }
            }
        }
        finally
        {
            SettingsService.Instance.Current.OcrTranslateView = oldView;
            ThemeService.ApplyTheme(AppTheme.Dark);
        }
    }

    static void SaveWindowPng(Window w, string path)
    {
        var visual = w.Content as FrameworkElement ?? (FrameworkElement)w;
        var rtb = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(visual.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(visual.ActualHeight)), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    static void Invoke(object target, string method) =>
        target.GetType().GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(target, null);

    static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false);
        if (!task.IsCompleted) Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
