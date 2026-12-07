using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using FlashTrans.Views;
using PdfSharp.Drawing;

namespace FlashTrans.SelfTest;

static partial class DocumentProbe
{
    static void RunM2Probes(Action<string, Action> step)
    {
        step("M2：PDF 页码范围解析、越界拒绝与断点隔离", () => InTemp(PdfPageRangeParsing));
        step("M2：原生 WinRT PDF 渲染 + 混合扫描页本机 OCR 翻译", () => InTemp(ScannedAndHybridPdfOcr));
        step("M2：单批失败保留已完成批次 + 仅重试失败批次 + 连续失败熔断", () => InTemp(PartialFailureAndRetryFailedOnly));
        step("M2：窗口页码范围、OCR 阶段进度与失败批次局部重试联动", () => InTemp(WindowM2Flow));
    }

    static void PdfPageRangeParsing(string root)
    {
        var (allPages, allCanon, allSub) = DocumentFormats.ParsePdfPageRange("", 10);
        Check(allPages.Length == 10 && !allSub && allCanon == "1-10", "空页码范围未选择全部页");

        var (subPages, subCanon, isSub) = DocumentFormats.ParsePdfPageRange("1, 3-5，8～9", 10);
        Check(isSub && subPages.SequenceEqual([1, 3, 4, 5, 8, 9]) && subCanon == "1,3-5,8-9",
            "复合页码范围解析错误：" + subCanon);

        var (openStart, _, _) = DocumentFormats.ParsePdfPageRange("-3", 10);
        Check(openStart.SequenceEqual([1, 2, 3]), "前开放区间解析错误");

        var (openEnd, _, _) = DocumentFormats.ParsePdfPageRange("8-", 10);
        Check(openEnd.SequenceEqual([8, 9, 10]), "后开放区间解析错误");

        Throws<FormatException>(() => DocumentFormats.ParsePdfPageRange("0", 10));
        Throws<FormatException>(() => DocumentFormats.ParsePdfPageRange("5-2", 10));
        Throws<FormatException>(() => DocumentFormats.ParsePdfPageRange("1,,2", 10));
        Throws<FormatException>(() => DocumentFormats.ParsePdfPageRange("abc", 10));
        Throws<ArgumentOutOfRangeException>(() => DocumentFormats.ParsePdfPageRange("11", 10));
        Throws<ArgumentOutOfRangeException>(() => DocumentFormats.ParsePdfPageRange("1-11", 10));

        // 同一份 PDF 的不同页码范围必须拥有各自独立的断点与输出文件名后缀。
        var pdfPath = Path.Combine(root, "book.pdf");
        using (var stream = File.Create(pdfPath)) DocumentFormats.WritePdfText(stream,
            [["Hello page one"], ["Hello page two"], ["Hello page three"]]);

        var store = new DocumentCheckpointStore(root);
        var p1 = DocumentTranslation.Load(pdfPath, DocumentTranslation.DefaultBatchCharacters, default,
            new DocumentLoadOptions(PdfPageRange: "1"));
        var t1 = new TestTranslator();
        DocumentTranslation.RunAsync(p1, t1, "en", "zh-CN", "same", null, default, checkpoints: store).GetAwaiter().GetResult();
        var saved1 = p1.SaveCopy(root, "zh-CN");
        Check(Path.GetFileName(saved1) == "book_p1_译文_zh-CN.pdf", "子页码范围输出文件名错误：" + saved1);

        var p2 = DocumentTranslation.Load(pdfPath, DocumentTranslation.DefaultBatchCharacters, default,
            new DocumentLoadOptions(PdfPageRange: "2"));
        var t2 = new TestTranslator();
        DocumentTranslation.RunAsync(p2, t2, "en", "zh-CN", "same", null, default, checkpoints: store).GetAwaiter().GetResult();
        Check(t2.Inputs.Any(s => s.Contains("page two")) && !t2.Inputs.Any(s => s.Contains("page one")),
            "不同页码范围误复用了断点：" + string.Join("|", t2.Inputs));
    }

    static byte[] RenderSyntheticPagePng(params string[] paragraphs)
    {
        const int width = 1240, height = 1754;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            double y = 140;
            foreach (var para in paragraphs)
            {
                var ft = new FormattedText(para, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    typeface, 44, Brushes.Black, 1.0)
                {
                    MaxTextWidth = width - 200
                };
                dc.DrawText(ft, new Point(100, y));
                y += ft.Height + 110;
            }
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    static string CreateHybridScannedPdf(string root, string fileName)
    {
        var path = Path.Combine(root, fileName);
        using var pdf = new PdfSharp.Pdf.PdfDocument();
        // 第 1 页：原生文本层
        var p1 = pdf.AddPage();
        p1.Size = PdfSharp.PageSize.A4;
        using (var g = XGraphics.FromPdfPage(p1))
            g.DrawString("Hello native text page one", new XFont("Arial", 16), XBrushes.Black, new XPoint(60, 80));

        // 第 2 页：纯图像扫描页（无任何 PDF 文本操作符）
        var p2 = pdf.AddPage();
        p2.Size = PdfSharp.PageSize.A4;
        var img2Bytes = RenderSyntheticPagePng("Hello scanned world", "Second paragraph for OCR");
        using (var ms2 = new MemoryStream(img2Bytes))
        using (var img2 = XImage.FromStream(ms2))
        using (var g = XGraphics.FromPdfPage(p2))
            g.DrawImage(img2, 0, 0, p2.Width.Point, p2.Height.Point);

        // 第 3 页：纯图像扫描页（用于测试页码范围 1-2 不处理第 3 页）
        var p3 = pdf.AddPage();
        p3.Size = PdfSharp.PageSize.A4;
        var img3Bytes = RenderSyntheticPagePng("Third excluded page");
        using (var ms3 = new MemoryStream(img3Bytes))
        using (var img3 = XImage.FromStream(ms3))
        using (var g = XGraphics.FromPdfPage(p3))
            g.DrawImage(img3, 0, 0, p3.Width.Point, p3.Height.Point);

        pdf.Save(path);
        return path;
    }

    static void ScannedAndHybridPdfOcr(string root)
    {
        var hybrid = CreateHybridScannedPdf(root, "hybrid-scan.pdf");
        var pdfBytes = File.ReadAllBytes(hybrid);

        // 1. 直接验证原生 WinRT PDF 渲染器能把扫描页渲染为清晰非空 BGRA32 位图。
        using (var native = NativePdfDocument.OpenAsync(pdfBytes, default).GetAwaiter().GetResult())
        {
            Check(native.PageCount == 3, "WinRT PDF 页数错误：" + native.PageCount);
            var rendered = native.RenderPageAsync(1, default).GetAwaiter().GetResult();
            Check(rendered.Width >= 1000 && rendered.Height >= 1000 && rendered.Pixels.Length == rendered.Width * rendered.Height * 4,
                $"WinRT PDF 渲染尺寸异常：{rendered.Width}x{rendered.Height}");
            var darkPixels = 0;
            for (var i = 0; i < rendered.Pixels.Length; i += 4)
                if (rendered.Pixels[i] < 120 && rendered.Pixels[i + 1] < 120 && rendered.Pixels[i + 2] < 120) darkPixels++;
            Check(darkPixels > 500, "WinRT PDF 渲染结果几乎全白，未画出扫描图像内容：" + darkPixels);
        }

        // 2. 验证快速探测能识别文本页与扫描页数量。
        var allInspect = DocumentTranslation.InspectPdf(hybrid);
        Check(allInspect.TotalPages == 3 && allInspect.SelectedPages == 3 && allInspect.ScannedPages == 2,
            $"PDF 探测数量不对：{allInspect}");
        var subInspect = DocumentTranslation.InspectPdf(hybrid, "1-2");
        Check(subInspect.TotalPages == 3 && subInspect.SelectedPages == 2 && subInspect.ScannedPages == 1 && subInspect.CanonicalRange == "1-2",
            $"PDF 子范围探测不对：{subInspect}");

        // 3. 验证混合 PDF（1-2 页）：第 1 页走 PdfPig，第 2 页走本机 OCR 且上报阶段进度，第 3 页不处理。
        var stages = new List<string>();
        var progress = new SyncProgress<DocumentProgress>(p => stages.Add(p.Message));
        var doc = DocumentTranslation.Load(hybrid, DocumentTranslation.DefaultBatchCharacters, default,
            new DocumentLoadOptions(PdfPageRange: "1-2", OcrLanguage: "en", Progress: progress));

        Check(doc.PdfTotalPages == 3 && doc.PdfSelectedPages == 2 && doc.PdfOcrPages == 1,
            $"PDF 元信息异常：{doc.PdfTotalPages}/{doc.PdfSelectedPages}/{doc.PdfOcrPages}");
        Check(stages.Any(s => s.Contains("正在 OCR 第 1/1 页")), "缺少 OCR 阶段进度上报：" + string.Join(" | ", stages));
        var allText = string.Join("\n", doc.Units.Select(u => u.Input));
        Check(allText.Contains("Hello native text page one", StringComparison.OrdinalIgnoreCase), "第 1 页文本层丢失：" + allText);
        Check(allText.Contains("scanned", StringComparison.OrdinalIgnoreCase) && allText.Contains("world", StringComparison.OrdinalIgnoreCase),
            "第 2 页扫描图本机 OCR 未识别出正文：" + allText);
        Check(!allText.Contains("excluded", StringComparison.OrdinalIgnoreCase), "超范围的第 3 页被误纳入：" + allText);

        // 4. 翻译并导出重排 PDF 与双语 HTML，核对原页码页眉与译文。
        DocumentTranslation.RunAsync(doc, new TestTranslator(), "en", "zh-CN", "ocr-test", null, default).GetAwaiter().GetResult();
        var outPdf = doc.SaveCopy(root, "zh-CN");
        var outHtml = doc.SaveCopy(root, "zh-CN", bilingual: true);
        Check(Path.GetFileName(outPdf) == "hybrid-scan_p1-2_译文_zh-CN.pdf", "扫描 PDF 输出命名不对：" + outPdf);
        using (var parsed = UglyToad.PdfPig.PdfDocument.Open(outPdf))
        {
            var outputText = string.Concat(parsed.GetPages().Select(p => p.Text));
            Check(outputText.Contains("Source page 1") && outputText.Contains("Source page 2")
                && outputText.Contains("你好") && outputText.Contains("世界"),
                "扫描 PDF 译文重排结果缺少页码或中文译文：" + outputText);
        }
        var html = File.ReadAllText(outHtml);
        Check(html.Contains("你好") && html.Contains("世界"), "扫描 PDF 双语 HTML 缺少译文");
    }

    static void PartialFailureAndRetryFailedOnly(string root)
    {
        var path = PutText(root, "multi.txt", "Hello one\nHello two\nHello three\nHello four\nHello five");
        var doc = DocumentTranslation.Load(path);
        Check(doc.Count == 5, "测试文档段数应为 5：" + doc.Count);

        var store = new DocumentCheckpointStore(root);
        var failTarget = new HashSet<string>(StringComparer.Ordinal) { "Hello two", "Hello four" };
        var translator = new FlakyTranslator(input => failTarget.Contains(input) ? "429 rate limited" : null);

        var ex = Throws<InvalidOperationException>(() =>
            DocumentTranslation.RunAsync(doc, translator, "en", "zh-CN", "partial", null, default, checkpoints: store)
                .GetAwaiter().GetResult());
        Check(ex.Message.Contains("第 2、4 批") && ex.Message.Contains("仅重试失败批次"), "失败提示不明确：" + ex.Message);
        Check(doc.Completed == 3 && doc.FailedCount == 2 && doc.HasFailures,
            $"局部失败状态不对：Completed={doc.Completed}, Failed={doc.FailedCount}");
        Check(doc.FailedBatches.Select(f => f.BatchNumber).SequenceEqual([2, 4]), "失败批次编号不对");
        Check(doc.FailedBatches.All(f => f.Reason.Contains("429")), "失败原因未记录");
        Throws<InvalidOperationException>(() => doc.SaveAs(Path.Combine(root, "incomplete.txt")));

        // 修复故障后仅重试失败批次：只应发送第 2、4 批，绝不重复已成功的第 1、3、5 批。
        failTarget.Clear();
        translator.Inputs.Clear();
        DocumentTranslation.RunAsync(doc, translator, "en", "zh-CN", "partial", null, default, checkpoints: store, retryFailedOnly: true)
            .GetAwaiter().GetResult();
        Check(translator.Inputs.SequenceEqual(["Hello two", "Hello four"]),
            "局部重试重复翻译了已成功批次：" + string.Join(" | ", translator.Inputs));
        Check(doc.IsComplete && !doc.HasFailures && doc.FailedCount == 0, "补齐后文档未标记完成");

        var outTxt = Path.Combine(root, "complete.txt");
        doc.SaveAs(outTxt);
        Check(File.ReadAllText(outTxt, Utf8) == "你好 one\n你好 two\n你好 three\n你好 four\n你好 five",
            "局部补齐后写出的文档内容不完整：" + File.ReadAllText(outTxt, Utf8));
        var outHtml = Path.Combine(root, "complete.html");
        doc.SaveAs(outHtml, bilingual: true);
        Check(File.ReadAllText(outHtml).Contains("你好 two") && File.ReadAllText(outHtml).Contains("你好 four"),
            "局部补齐后双语 HTML 不完整");

        // 连续 3 批失败熔断：6 批全坏时只应跑 3 批 × 3 次 = 9 次，避免无效刷接口。
        var allBadDoc = DocumentTranslation.Load(PutText(root, "bad6.txt", "Hello a\nHello b\nHello c\nHello d\nHello e\nHello f"));
        var alwaysFail = new FlakyTranslator(_ => "503 service unavailable");
        Throws<InvalidOperationException>(() =>
            DocumentTranslation.RunAsync(allBadDoc, alwaysFail, "en", "zh-CN", "bad6", null, default).GetAwaiter().GetResult());
        Check(alwaysFail.Inputs.Count == 9 && allBadDoc.FailedCount == 3 && allBadDoc.Completed == 0,
            $"连续失败熔断未生效：requests={alwaysFail.Inputs.Count}, failed={allBadDoc.FailedCount}");
    }

    static void WindowM2Flow(string root)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var failBatchTwo = true;
        var requests = 0;
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                using var data = new MemoryStream();
                var buffer = new byte[4096];
                while (true)
                {
                    var count = await stream.ReadAsync(buffer, stop.Token);
                    if (count == 0) break;
                    data.Write(buffer, 0, count);
                    var raw = Encoding.UTF8.GetString(data.ToArray());
                    var headerEnd = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd < 0) continue;
                    var match = Regex.Match(raw[..headerEnd], @"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase);
                    if (!match.Success || data.Length < headerEnd + 4 + int.Parse(match.Groups[1].Value)) continue;
                    Interlocked.Increment(ref requests);
                    using var doc = JsonDocument.Parse(raw[(headerEnd + 4)..]);
                    var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
                    string body;
                    string status;
                    if (Volatile.Read(ref failBatchTwo) && content.Contains("FAIL_TWO", StringComparison.Ordinal))
                    {
                        status = "429 Too Many Requests";
                        body = "{\"error\":{\"message\":\"rate limited on batch 2\"}}";
                    }
                    else
                    {
                        status = "200 OK";
                        var translated = content.Replace("Hello", "你好").Replace("world", "世界").Replace("FAIL_TWO", "恢复成功");
                        body = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = translated } } } });
                    }
                    var response = Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                    await stream.WriteAsync(response, stop.Token);
                    break;
                }
            }
        }, stop.Token);

        var settings = SettingsService.Instance.Current;
        var (oldSource, oldTarget, oldBilingual, oldDelay) = (settings.DocumentSourceLang, settings.DocumentTargetLang, settings.DocumentBilingualOutput, settings.DocumentRequestDelayMs);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            settings.DocumentSourceLang = "en"; settings.DocumentTargetLang = "zh-CN";
            settings.DocumentBilingualOutput = false; settings.DocumentRequestDelayMs = 0;
            var window = new DocumentTranslationWindow(new DocumentHistoryService(root)) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show(); window.UpdateLayout();
                window.SetOutputDirectory(root);
                var cfg = new ProviderConfig
                {
                    Id = "m2-local", Name = "M2 本机测试", Kind = ProviderKind.OpenAiCompat, Enabled = true,
                    Options = new() { ["baseUrl"] = $"http://127.0.0.1:{port}", ["model"] = "mock" }
                };
                window.Providers.Items.Add(new ComboBoxItem { Content = cfg.Name, Tag = cfg });
                window.Providers.SelectedIndex = window.Providers.Items.Count - 1;

                // A. 窗口内单批失败 -> 显示失败清单与「仅重试失败批次」按钮 -> 一键补齐并保存完整文件。
                var textFile = PutText(root, "retry-ui.txt", "Hello one\nFAIL_TWO\nHello three");
                PumpUntil(window.LoadFileAsync(textFile));
                PumpUntil(window.TranslateFileAsync());
                window.UpdateLayout();
                Check(window.FailedPanel.Visibility == Visibility.Visible && window.RetryFailedButton.Visibility == Visibility.Visible,
                    "单批失败后未显示失败面板或「仅重试失败批次」按钮");
                Check(window.FailedTitle.Text.Contains("共 1 批") && window.FailedTitle.Text.Contains("已完成 2/3 批"),
                    "失败面板汇总文案不对：" + window.FailedTitle.Text);

                Volatile.Write(ref failBatchTwo, false);
                var beforeRetry = Volatile.Read(ref requests);
                PumpUntil(window.RetryFailedAsync());
                window.UpdateLayout();
                Check(Volatile.Read(ref requests) - beforeRetry == 1,
                    "窗口局部重试发送了多余请求：" + (Volatile.Read(ref requests) - beforeRetry));
                Check(window.FailedPanel.Visibility == Visibility.Collapsed && window.RetryFailedButton.Visibility == Visibility.Collapsed,
                    "补齐后未隐藏失败面板");
                var retriedOutput = Path.Combine(root, "retry-ui_译文_zh-CN.txt");
                Check(File.Exists(retriedOutput) && File.ReadAllText(retriedOutput) == "你好 one\n恢复成功\n你好 three",
                    "局部重试保存的译文内容不对");

                // B. 窗口打开混合扫描 PDF -> 显示页码范围卡片且不立即卡住 OCR -> 填入 1-2 后点击开始翻译。
                var hybridPdf = CreateHybridScannedPdf(root, "ui-scan.pdf");
                PumpUntil(window.LoadFileAsync(hybridPdf));
                window.UpdateLayout();
                Check(window.PdfRangePanel.Visibility == Visibility.Visible && window.PdfPageInfo.Text.Contains("扫描页"),
                    "打开扫描 PDF 后未展示页码范围与扫描页提示：" + window.PdfPageInfo.Text);
                window.PdfPageRangeBox.Text = "1-2";
                PumpUntil(window.ApplyPdfRangeAsync());
                Check(window.PdfPageInfo.Text.Contains("已选 2/3 页"), "应用 PDF 页码范围未更新提示：" + window.PdfPageInfo.Text);
                var ok = PumpUntilResult(window.TranslateFileAsync());
                Check(ok, "窗口内扫描 PDF 翻译失败：" + window.Status.Text);
                Check(File.Exists(Path.Combine(root, "ui-scan_p1-2_译文_zh-CN.pdf")), "窗口扫描 PDF 未保存指定范围译文");
            }
            finally { window.Close(); }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            settings.DocumentSourceLang = oldSource; settings.DocumentTargetLang = oldTarget;
            settings.DocumentBilingualOutput = oldBilingual; settings.DocumentRequestDelayMs = oldDelay;
            SettingsService.Instance.Save();
            stop.Cancel(); listener.Stop();
            try { server.GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException) { }
        }
    }

    static T PumpUntilResult<T>(Task<T> task)
    {
        PumpUntil(task);
        return task.GetAwaiter().GetResult();
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    sealed class FlakyTranslator(Func<string, string?> failReason) : ITranslator
    {
        public string Id => "flaky";
        public string Name => "故障注入测试源";
        public ProviderKind Kind => ProviderKind.OpenAiCompat;
        public int TimeoutMs => 10000;
        public bool BatchTargets => false;
        public string? ConfigError => null;
        public List<string> Inputs { get; } = [];

        public Task<TranslateResult> TranslateAsync(TranslateRequest req, CancellationToken ct)
        {
            Inputs.Add(req.Text);
            if (failReason(req.Text) is { } reason)
                throw new ProviderException(reason);
            var translated = req.Text.Replace("Hello", "你好").Replace("world", "世界");
            return Task.FromResult(new TranslateResult { ProviderId = Id, Texts = new() { [req.SingleTarget] = translated } });
        }
    }
}
