using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using FlashTrans.Core;
using FlashTrans.Interop;
using PdfSharp.Drawing;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace FlashTrans.Services;

internal static partial class DocumentFormats
{
    const int MaxPdfTotalPages = 2000;
    const int MaxPdfSelectedPages = 500;

    internal static (int[] Pages, string CanonicalRange, bool IsSubset) ParsePdfPageRange(string? expression, int totalPages)
    {
        if (totalPages <= 0) throw new InvalidDataException("PDF 没有有效页面。");
        var text = expression?.Trim() ?? "";
        if (text.Length == 0 || text.Equals("全部", StringComparison.OrdinalIgnoreCase)
            || text.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (totalPages > MaxPdfSelectedPages)
                throw new InvalidDataException($"PDF 共 {totalPages} 页，单次最多处理 {MaxPdfSelectedPages} 页，请填写页码范围（如 1-50）分批翻译。");
            return (Enumerable.Range(1, totalPages).ToArray(), $"1-{totalPages}", false);
        }

        var normalized = text
            .Replace('，', ',')
            .Replace('、', ',')
            .Replace(';', ',')
            .Replace('；', ',')
            .Replace('–', '-')
            .Replace('—', '-')
            .Replace('~', '-')
            .Replace('～', '-');
        var segments = normalized.Split(',');
        var selected = new SortedSet<int>();
        foreach (var rawSegment in segments)
        {
            var part = rawSegment.Trim();
            if (part.Length == 0)
                throw new FormatException("页码范围格式无效，请使用如 1-20 或 1,3-5 的格式。");
            var dashIndex = part.IndexOf('-');
            if (dashIndex < 0)
            {
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var page) || page <= 0)
                    throw new FormatException($"页码“{part}”无效，请使用大于 0 的整数或区间（如 1-20）。");
                if (page > totalPages)
                    throw new ArgumentOutOfRangeException(nameof(expression), $"页码 {page} 超出文档总页数（共 {totalPages} 页）。");
                selected.Add(page);
                continue;
            }
            if (part.IndexOf('-', dashIndex + 1) >= 0)
                throw new FormatException($"页码区间“{part}”格式无效，请使用如 1-20 的格式。");

            var left = part[..dashIndex].Trim();
            var right = part[(dashIndex + 1)..].Trim();
            if (left.Length == 0 && right.Length == 0)
                throw new FormatException("页码区间缺少起止页码，请使用如 1-20 的格式。");

            var start = 1;
            var end = totalPages;
            if (left.Length > 0 && (!int.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start <= 0))
                throw new FormatException($"起始页码“{left}”无效。");
            if (right.Length > 0 && (!int.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end <= 0))
                throw new FormatException($"结束页码“{right}”无效。");
            if (start > end)
                throw new FormatException($"页码区间“{part}”无效：起始页不能大于结束页。");
            if (start > totalPages || end > totalPages)
                throw new ArgumentOutOfRangeException(nameof(expression), $"页码区间“{part}”超出文档总页数（共 {totalPages} 页）。");

            for (var p = start; p <= end; p++) selected.Add(p);
        }

        if (selected.Count == 0)
            throw new FormatException("页码范围为空，请留空翻译全部页或输入如 1-20。");
        if (selected.Count > MaxPdfSelectedPages)
            throw new InvalidDataException($"已选 {selected.Count} 页，单次最多处理 {MaxPdfSelectedPages} 页，请缩小页码范围。");

        var pages = selected.ToArray();
        var isSubset = pages.Length != totalPages;
        return (pages, FormatCanonicalRange(pages), isSubset);
    }

    static string FormatCanonicalRange(int[] sortedPages)
    {
        if (sortedPages.Length == 0) return "";
        var parts = new List<string>();
        var runStart = sortedPages[0];
        var prev = sortedPages[0];
        for (var i = 1; i < sortedPages.Length; i++)
        {
            if (sortedPages[i] == prev + 1) { prev = sortedPages[i]; continue; }
            parts.Add(runStart == prev ? runStart.ToString(CultureInfo.InvariantCulture) : $"{runStart}-{prev}");
            runStart = prev = sortedPages[i];
        }
        parts.Add(runStart == prev ? runStart.ToString(CultureInfo.InvariantCulture) : $"{runStart}-{prev}");
        return string.Join(",", parts);
    }

    internal static PdfInspection InspectPdf(string path, string? pageRange, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        ct.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaxFileBytes) throw new InvalidDataException("文件超过 64 MB，请拆分后翻译。");
        var data = new byte[checked((int)input.Length)];
        input.ReadExactly(data);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(data);
        if (pdf.Structure.Trailer.EncryptionToken is not null)
            throw new NotSupportedException("暂不支持加密 PDF，请使用有权处理的未加密副本。");
        if (pdf.NumberOfPages > MaxPdfTotalPages)
            throw new InvalidDataException($"PDF 超过 {MaxPdfTotalPages} 页，请拆分后翻译。");

        var (selectedPages, canonicalRange, isSubset) = ParsePdfPageRange(pageRange, pdf.NumberOfPages);
        var scannedPages = 0;
        foreach (var n in selectedPages)
        {
            ct.ThrowIfCancellationRequested();
            var page = pdf.GetPage(n);
            if (!HasUsableTextLayer(page)) scannedPages++;
        }
        return new PdfInspection(pdf.NumberOfPages, selectedPages.Length, scannedPages, isSubset ? canonicalRange : "");
    }

    static bool HasUsableTextLayer(UglyToad.PdfPig.Content.Page page)
    {
        if (page.Letters.Count == 0) return false;
        if (page.Letters.Count > 100000) return true;
        var words = page.GetWords(NearestNeighbourWordExtractor.Instance).ToArray();
        if (words.Length == 0) return false;
        var hasText = false;
        foreach (var word in words)
        {
            var text = word.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Contains('�') || text.Contains('\0')) return false;
            hasText = true;
        }
        return hasText;
    }

    static List<string>? TryExtractTextLayer(UglyToad.PdfPig.Content.Page page)
    {
        if (page.Letters.Count > 100000) throw new InvalidDataException("PDF 单页文字过多，已停止解析。");
        var words = page.GetWords(NearestNeighbourWordExtractor.Instance).ToArray();
        if (words.Length == 0) return null;
        var blocks = RecursiveXYCut.Instance.GetBlocks(words);
        if (blocks.Count > 2000) throw new InvalidDataException("PDF 单页布局过于复杂，请先转换为文本或 DOCX。");
        // PDF 经常先绘制页脚再绘制正文；阅读顺序不能跟着绘制时间走。
        var ordered = new UnsupervisedReadingOrderDetector(5,
            UnsupervisedReadingOrderDetector.SpatialReasoningRules.ColumnWise, false).Get(blocks);
        var paragraphs = new List<string>();
        foreach (var block in ordered)
        {
            var original = block.Text.Replace("\r", "").Replace("\n", " ").Trim();
            if (original.Length == 0) continue;
            if (original.Contains('�') || original.Contains('\0'))
                return null; // 字符映射异常时自动回退至本机 OCR
            paragraphs.Add(original);
        }
        return paragraphs.Count == 0 ? null : paragraphs;
    }

    static void LoadPdf(TranslationDocument doc, byte[] data, DocumentLoadOptions? options, CancellationToken ct)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(data);
        if (pdf.Structure.Trailer.EncryptionToken is not null)
            throw new NotSupportedException("暂不支持加密 PDF，请使用有权处理的未加密副本。");
        if (pdf.NumberOfPages > MaxPdfTotalPages)
            throw new InvalidDataException($"PDF 超过 {MaxPdfTotalPages} 页，请拆分后翻译。");

        var (selectedPages, canonicalRange, isSubset) = ParsePdfPageRange(options?.PdfPageRange, pdf.NumberOfPages);
        doc.PdfTotalPages = pdf.NumberOfPages;
        doc.PdfSelectedPages = selectedPages.Length;
        doc.SelectionKey = isSubset ? "pages:" + canonicalRange : "";
        doc.SelectionLabel = isSubset ? canonicalRange : "";

        // 第一遍快速提取文本层，并准确统计需要本机 OCR 的页数，便于显示“正在 OCR 第 N/M 页”。
        var extracted = new Dictionary<int, List<string>>(selectedPages.Length);
        var ocrNeeded = new List<int>();
        foreach (var n in selectedPages)
        {
            ct.ThrowIfCancellationRequested();
            var page = pdf.GetPage(n);
            var textLayer = TryExtractTextLayer(page);
            if (textLayer is not null) extracted[n] = textLayer;
            else ocrNeeded.Add(n);
        }

        doc.PdfOcrPages = ocrNeeded.Count;
        var emptyOcrPages = new List<int>();
        if (ocrNeeded.Count > 0)
        {
            var ocrLanguage = string.IsNullOrWhiteSpace(options?.OcrLanguage) ? Languages.Auto : options.OcrLanguage;
            var ocrEngine = options?.OcrEngine ?? SettingsService.Instance.Current.OcrEngine;
            var progress = options?.Progress;
            using var nativePdf = NativePdfDocument.OpenAsync(data, ct).GetAwaiter().GetResult();
            for (var idx = 0; idx < ocrNeeded.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                var pageNumber = ocrNeeded[idx];
                var suffix = ocrNeeded.Count != selectedPages.Length || isSubset ? $"（原第 {pageNumber} 页）" : "";
                progress?.Report(new DocumentProgress(idx, ocrNeeded.Count, $"正在 OCR 第 {idx + 1}/{ocrNeeded.Count} 页{suffix}"));
                var rendered = nativePdf.RenderPageAsync((uint)(pageNumber - 1), ct).GetAwaiter().GetResult();
                var recognized = OcrService.RecognizeAsync(rendered, ocrLanguage, ct, ocrEngine).GetAwaiter().GetResult();
                var paragraphs = SplitOcrParagraphs(recognized);
                if (paragraphs.Count == 0) emptyOcrPages.Add(pageNumber);
                extracted[pageNumber] = paragraphs;
                progress?.Report(new DocumentProgress(idx + 1, ocrNeeded.Count,
                    idx + 1 == ocrNeeded.Count ? "本机 OCR 完成，准备翻译" : $"正在 OCR 第 {idx + 1}/{ocrNeeded.Count} 页{suffix}"));
            }
        }

        var pages = new List<(int SourcePage, List<string> Paragraphs)>(selectedPages.Length);
        foreach (var n in selectedPages)
        {
            ct.ThrowIfCancellationRequested();
            var rawParagraphs = extracted[n];
            if (rawParagraphs.Count == 0) continue;
            var mutable = new List<string>(rawParagraphs.Count);
            foreach (var original in rawParagraphs)
            {
                var index = mutable.Count;
                mutable.Add(original);
                AddGroup(doc, [new(original, value => mutable[index] = value)]);
            }
            pages.Add((n, mutable));
            if (doc.Count > 20000 || doc.CharacterCount > 2_000_000)
                throw new InvalidDataException("PDF 正文超过处理上限，请通过页码范围拆分文件。");
        }

        if (ocrNeeded.Count == 0)
            doc.Warnings.Add("PDF 在本机提取文本层，生成 A4 正文重排版 PDF；不保留原图片、表格、公式与版式。多栏阅读顺序需人工核对。双语模式另存 HTML 阅读副本。");
        else
            doc.Warnings.Add($"PDF 已通过本机 OCR 识别 {ocrNeeded.Count} 页扫描页（共处理 {selectedPages.Length} 页，未上传原 PDF），生成 A4 正文重排版 PDF；不保留原图片、表格、公式与版式。识别结果建议核对。双语模式另存 HTML 阅读副本。");

        if (isSubset)
            doc.Warnings.Add($"仅处理选定页码范围：{canonicalRange}（共 {selectedPages.Length}/{pdf.NumberOfPages} 页）。");
        if (emptyOcrPages.Count > 0)
        {
            var sample = string.Join("、", emptyOcrPages.Take(6));
            doc.Warnings.Add($"第 {sample}{(emptyOcrPages.Count > 6 ? " 等" : "")} 页经本机 OCR 未识别到可翻译正文，已略过。");
        }
        doc.Write = stream => WritePdfText(stream, pages);
    }

    internal static List<string> SplitOcrParagraphs(string ocrText)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(ocrText)) return result;
        var normalized = ocrText.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var blocks = Regex.Split(normalized, @"\n[ \t]*\n+");
        foreach (var block in blocks)
        {
            var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0) continue;
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                if (sb.Length > 0)
                {
                    var prevLast = sb[^1];
                    var nextFirst = line[0];
                    if (prevLast == '-' && sb.Length >= 2 && IsAsciiLetter(sb[^2]) && nextFirst is >= 'a' and <= 'z')
                    {
                        sb.Length--;
                    }
                    else if (!IsCjkOrFullwidth(prevLast) || !IsCjkOrFullwidth(nextFirst))
                    {
                        sb.Append(' ');
                    }
                }
                sb.Append(line);
            }
            var paragraph = sb.ToString().Trim();
            if (paragraph.Length > 0) result.Add(paragraph);
        }
        return result;
    }

    static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    static bool IsCjkOrFullwidth(char c) =>
        c is >= '　' and <= 'ヿ'
        or >= '㐀' and <= '䶿'
        or >= '一' and <= '鿿'
        or >= '豈' and <= '﫿'
        or >= '！' and <= '･';

    internal static void WritePdfText(Stream stream, IReadOnlyList<List<string>> pages) =>
        WritePdfText(stream, pages.Select((p, i) => (i + 1, p)).ToArray());

    internal static void WritePdfText(Stream stream, IReadOnlyList<(int SourcePage, List<string> Paragraphs)> pages)
    {
        // WPF 构建通过 Windows 字体解析并嵌入子集，不依赖网络下载字体。
        var runes = pages.SelectMany(p => p.Paragraphs).SelectMany(p => p.EnumerateRunes()).Where(r => !Rune.IsWhiteSpace(r)).Distinct().ToArray();
        XFont? font = null;
        foreach (var family in new[] { "Microsoft YaHei", "SimHei", "Segoe UI", "Arial" })
        {
            var typeface = new Typeface(family);
            if (!typeface.TryGetGlyphTypeface(out var glyphs) ||
                runes.Any(r => !glyphs.CharacterToGlyphMap.TryGetValue(r.Value, out var glyph) || glyph == 0)) continue;
            try { font = new XFont(typeface, 11, new XPdfFontOptions(PdfSharp.Pdf.PdfFontEncoding.Unicode)); break; }
            catch (InvalidOperationException) { /* 某些 Windows TTC 不能由 PDFsharp 嵌入，尝试覆盖全部字符的本机 TTF。 */ }
        }
        if (font is null) throw new NotSupportedException("没有能覆盖正文且可嵌入的系统字体，请安装对应语言字体，或选择双语 HTML 输出。");
        foreach (var paragraph in pages.SelectMany(p => p.Paragraphs))
        foreach (var rune in paragraph.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            if (rune.Value is >= 0x0590 and <= 0x0FFF)
                throw new NotSupportedException("当前 PDF 字体或排版不支持部分字符，请改用双语 HTML 输出以保留文字。");
        }
        using var output = new PdfSharp.Pdf.PdfDocument();
        output.Info.Title = "FlashTrans · 正文译文";
        var labelFont = font;
        XGraphics? graphics = null;
        double y = 0;
        const double left = 48, width = 499, bottom = 787, lineHeight = 19;
        var currentSourcePage = 0;
        void NewPage()
        {
            graphics?.Dispose();
            var page = output.AddPage(); page.Size = PdfSharp.PageSize.A4;
            graphics = XGraphics.FromPdfPage(page);
            graphics.DrawString($"FlashTrans / Source page {currentSourcePage} / Reflowed text", labelFont, XBrushes.DimGray,
                new XRect(left, 24, width, 16), XStringFormats.TopLeft);
            graphics.DrawString(output.PageCount.ToString(), labelFont, XBrushes.DimGray,
                new XRect(left, 807, width, 16), XStringFormats.TopRight);
            y = 57;
        }
        void Line(string text)
        {
            if (y + lineHeight > bottom) NewPage();
            graphics!.DrawString(text, font, XBrushes.Black, new XRect(left, y, width, lineHeight), XStringFormats.TopLeft);
            y += lineHeight;
        }
        try
        {
            foreach (var (sourcePage, paragraphs) in pages)
            {
                currentSourcePage = sourcePage; NewPage();
                foreach (var paragraph in paragraphs)
                {
                    var line = "";
                    var elements = StringInfo.GetTextElementEnumerator(paragraph);
                    while (elements.MoveNext())
                    {
                        var element = elements.GetTextElement();
                        if (line.Length > 0 && graphics!.MeasureString(line + element, font).Width > width)
                        {
                            // 尽量整词换行，长网址/代码仍按 Unicode 文本元素安全折行。
                            var split = line.LastIndexOf(' ');
                            if (split > line.Length / 2) { Line(line[..split]); line = line[(split + 1)..]; }
                            else { Line(line); line = ""; }
                        }
                        line += element;
                    }
                    if (line.Length > 0) Line(line);
                    y += 10;
                }
            }
        }
        finally { graphics?.Dispose(); }
        if (output.PageCount == 0) throw new InvalidDataException("PDF 没有正文。");
        output.Save(stream, closeStream: false);
    }
}
