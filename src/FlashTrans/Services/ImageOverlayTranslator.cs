using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashTrans.Interop;

namespace FlashTrans.Services;

/// <summary>空间聚类后的段落块（原图物理像素坐标系）。</summary>
public sealed record ImageTextBlock(string SourceText, Rect Bounds, double LineHeight, int LineCount = 1);

/// <summary>附带译文的段落块，供「原图覆层」与「文本对照」双视图共享。</summary>
public sealed record TranslatedImageBlock(string SourceText, string TranslatedText, Rect Bounds, double LineHeight, int LineCount = 1);

/// <summary>
/// 图片原位覆层翻译的本地排版与渲染引擎：
/// 1) 将 OCR 零散文本框按空间邻近度聚合为自然段落，减少逐行翻译导致的语序割裂；
/// 2) 采样文本框外围底色生成纯色/微半透明遮罩，自动测算适配字号与行距并防止溢出；
/// 3) 全程在本地像素级渲染，输出与原图同尺寸的 BGRA32 位图。
/// </summary>
public static class ImageOverlayTranslator
{
    static readonly FontFamily OverlayFontFamily = new("Microsoft YaHei UI, Segoe UI, Arial");

    sealed class LineCluster
    {
        public readonly List<OcrTextRegion> Parts = [];
        public Rect Bounds;
        public double LineHeight;
        public string Text = "";
    }

    sealed class ParagraphCluster
    {
        public readonly List<LineCluster> Lines = [];
        public Rect Bounds;
        public double MedianLineHeight => Lines.Select(l => l.LineHeight).OrderBy(h => h).ElementAt(Lines.Count / 2);
    }

    internal static IReadOnlyList<ImageTextBlock> ClusterParagraphs(
        IReadOnlyList<OcrTextRegion> regions, int imageWidth, int imageHeight)
    {
        if (regions.Count == 0 || imageWidth <= 0 || imageHeight <= 0) return [];

        var valid = new List<OcrTextRegion>(regions.Count);
        foreach (var r in regions)
        {
            var text = r.Text?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            var x1 = Math.Clamp(r.Bounds.Left, 0, imageWidth);
            var y1 = Math.Clamp(r.Bounds.Top, 0, imageHeight);
            var x2 = Math.Clamp(r.Bounds.Right, 0, imageWidth);
            var y2 = Math.Clamp(r.Bounds.Bottom, 0, imageHeight);
            if (x2 - x1 < 2 || y2 - y1 < 2) continue;
            valid.Add(new OcrTextRegion(text, new Rect(x1, y1, x2 - x1, y2 - y1)));
        }
        if (valid.Count == 0) return [];

        // 第一步：合并同一视觉行中紧邻的碎片词框（保持列/独立按钮不被跨距合并）。
        var lines = MergeSameVisualLines(valid);

        // 第二步：纵向合并属于同一段落的多行，保留分栏、标题/正文和独立控件的边界。
        var paragraphs = MergeLinesIntoParagraphs(lines);

        // 第三步：按自然阅读顺序输出。
        var ordered = paragraphs
            .OrderBy(p => Math.Round(p.Bounds.Top / Math.Max(8, p.MedianLineHeight * 1.2)))
            .ThenBy(p => p.Bounds.Left)
            .Select(p => new ImageTextBlock(JoinLines(p.Lines), p.Bounds, p.MedianLineHeight, p.Lines.Count))
            .Where(b => !string.IsNullOrWhiteSpace(b.SourceText))
            .ToArray();
        return ordered;
    }

    static List<LineCluster> MergeSameVisualLines(List<OcrTextRegion> regions)
    {
        var sorted = regions.OrderBy(r => r.Bounds.Top).ThenBy(r => r.Bounds.Left).ToList();
        var clusters = new List<LineCluster>();

        foreach (var region in sorted)
        {
            LineCluster? target = null;
            var bestGap = double.MaxValue;
            foreach (var existing in clusters)
            {
                var minH = Math.Min(existing.Bounds.Height, region.Bounds.Height);
                var maxH = Math.Max(existing.Bounds.Height, region.Bounds.Height);
                if (maxH / Math.Max(1.0, minH) > 1.65) continue;

                var overlapY = Math.Min(existing.Bounds.Bottom, region.Bounds.Bottom)
                             - Math.Max(existing.Bounds.Top, region.Bounds.Top);
                if (overlapY < minH * 0.5) continue;

                var cy1 = existing.Bounds.Top + existing.Bounds.Height * 0.5;
                var cy2 = region.Bounds.Top + region.Bounds.Height * 0.5;
                if (Math.Abs(cy1 - cy2) > maxH * 0.48) continue;

                var gapX = Math.Max(region.Bounds.Left - existing.Bounds.Right,
                    existing.Bounds.Left - region.Bounds.Right);
                var maxInlineGap = Math.Max(maxH * 1.35, 16);
                if (gapX > maxInlineGap) continue;

                if (gapX < bestGap)
                {
                    bestGap = gapX;
                    target = existing;
                }
            }

            if (target is null)
            {
                clusters.Add(new LineCluster
                {
                    Parts = { region },
                    Bounds = region.Bounds,
                    LineHeight = region.Bounds.Height,
                });
            }
            else
            {
                target.Parts.Add(region);
                target.Bounds.Union(region.Bounds);
                target.LineHeight = target.Parts.Select(p => p.Bounds.Height).OrderBy(h => h).ElementAt(target.Parts.Count / 2);
            }
        }

        foreach (var line in clusters)
        {
            line.Parts.Sort((a, b) => a.Bounds.Left.CompareTo(b.Bounds.Left));
            var sb = new StringBuilder();
            foreach (var part in line.Parts)
            {
                if (sb.Length > 0 && NeedsSpaceBetween(sb[^1], part.Text[0]))
                    sb.Append(' ');
                sb.Append(part.Text);
            }
            line.Text = sb.ToString().Trim();
        }
        return clusters;
    }

    static List<ParagraphCluster> MergeLinesIntoParagraphs(List<LineCluster> lines)
    {
        var sorted = lines.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left).ToList();
        var paragraphs = new List<ParagraphCluster>();

        foreach (var line in sorted)
        {
            ParagraphCluster? match = null;
            var bestScore = double.MaxValue;
            var isListStart = StartsWithListMarker(line.Text);

            if (!isListStart)
            {
                foreach (var p in paragraphs)
                {
                    var prev = p.Lines[^1];
                    // 列表/小节引导标题（以冒号收尾的单行）保持独立，不把下方条目并入标题。
                    if (p.Lines.Count == 1 && EndsWithLeadInColon(prev.Text)) continue;

                    var minH = Math.Min(prev.LineHeight, line.LineHeight);
                    var maxH = Math.Max(prev.LineHeight, line.LineHeight);
                    if (maxH / Math.Max(1.0, minH) > 1.45) continue;

                    var gapY = line.Bounds.Top - prev.Bounds.Bottom;
                    if (gapY < -minH * 0.35 || gapY > maxH * 0.72) continue;

                    // 前一行以句末标点提前结束且明显短于下一行时，视为独立段落/条目结尾。
                    if (EndsWithSentencePunctuation(prev.Text)
                        && prev.Bounds.Width < Math.Max(p.Bounds.Width, line.Bounds.Width) * 0.78)
                        continue;

                    var overlapX = Math.Min(p.Bounds.Right, line.Bounds.Right)
                                 - Math.Max(p.Bounds.Left, line.Bounds.Left);
                    var minW = Math.Max(1.0, Math.Min(p.Bounds.Width, line.Bounds.Width));
                    var leftDiff = Math.Abs(line.Bounds.Left - p.Bounds.Left);
                    var centerDiff = Math.Abs((line.Bounds.Left + line.Bounds.Width * 0.5) - (p.Bounds.Left + p.Bounds.Width * 0.5));
                    var aligned = leftDiff <= Math.Max(maxH * 2.2, 24) || centerDiff <= Math.Max(maxH * 1.8, 22);
                    var overlapped = overlapX >= minW * 0.35;
                    if (!aligned || (!overlapped && leftDiff > maxH * 1.5)) continue;

                    // 防止短标题右侧误吞并另一栏内容。
                    var rightOvershoot = line.Bounds.Right - p.Bounds.Right;
                    if (rightOvershoot > Math.Max(maxH * 5.0, p.Bounds.Width * 0.65) && p.Lines.Count >= 2) continue;

                    var score = Math.Max(0, gapY) + leftDiff * 0.25;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        match = p;
                    }
                }
            }

            if (match is null)
            {
                paragraphs.Add(new ParagraphCluster { Lines = { line }, Bounds = line.Bounds });
            }
            else
            {
                match.Lines.Add(line);
                match.Bounds.Union(line.Bounds);
            }
        }

        return paragraphs;
    }

    static bool StartsWithListMarker(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.TrimStart();
        if (t.Length == 0) return false;

        var first = t[0];
        if (first is '•' or '·' or '▪' or '▫' or '▸' or '►' or '‣' or '◦' or '⁃'
            or '✓' or '✔' or '✕' or '✗' or '★' or '☆' or '→' or '⇒' or '➤' or '➢'
            or (>= '①' and <= '⑳'))
            return true;

        // 常见无序列表符号："- item"、"– item"、"* item"、"> quote"；兼顾 OCR 吞掉空格的 "-Made" / "-做…"
        if (first is '-' or '–' or '—' or '*' or '+' or '>')
        {
            if (t.Length == 1) return false;
            var second = t[1];
            return char.IsWhiteSpace(second) || (second is >= 'A' and <= 'Z') || IsCjkOrFullwidth(second);
        }

        // 括号序号："(1) "、"[1] "、"（1）"
        if (first is '(' or '[' or '（')
        {
            var close = first switch { '(' => ')', '[' => ']', _ => '）' };
            var idx = t.IndexOf(close, 1);
            if (idx is >= 2 and <= 4)
            {
                var inner = t[1..idx];
                if (inner.All(char.IsDigit)) return true;
            }
        }

        // 数字序号："1. "、"2) "、"1、"
        var digits = 0;
        while (digits < t.Length && digits < 3 && char.IsDigit(t[digits])) digits++;
        if (digits > 0 && digits < t.Length)
        {
            var sep = t[digits];
            if (sep == '、') return true;
            if (sep is '.' or ')' && (digits + 1 >= t.Length || char.IsWhiteSpace(t[digits + 1]) || IsCjkOrFullwidth(t[digits + 1])))
                return true;
        }

        // 单字母序号："a. "、"A) "
        if (t.Length >= 3 && IsAsciiLetter(first) && t[1] is '.' or ')' && char.IsWhiteSpace(t[2]))
            return true;

        return false;
    }

    static bool EndsWithLeadInColon(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var last = text.TrimEnd()[^1];
        return last is ':' or '：';
    }

    static bool EndsWithSentencePunctuation(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var last = text.TrimEnd()[^1];
        return last is '.' or '!' or '?' or '。' or '！' or '？' or ';' or '；' or ':' or '：';
    }

    /// <summary>判断译文与原文是否实质相同（忽略空白与大小写差异），避免把路径/专有名词重复重绘糊化。</summary>
    internal static bool IsEffectivelyUnchanged(string? source, string? translated)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(translated)) return false;
        var a = NormalizeComparable(source);
        var b = NormalizeComparable(translated);
        return a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    static string NormalizeComparable(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            sb.Append(ch switch
            {
                '–' or '—' or '－' => '-',
                '：' => ':',
                '，' => ',',
                '。' => '.',
                '（' => '(',
                '）' => ')',
                _ => ch,
            });
        }
        return sb.ToString();
    }

    static string JoinLines(List<LineCluster> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var text = line.Text;
            if (string.IsNullOrEmpty(text)) continue;
            if (sb.Length > 0)
            {
                var prevLast = sb[^1];
                var nextFirst = text[0];
                if (prevLast == '-' && sb.Length >= 2 && IsAsciiLetter(sb[^2]) && nextFirst is >= 'a' and <= 'z')
                    sb.Length--;
                else if (NeedsSpaceBetween(prevLast, nextFirst))
                    sb.Append(' ');
            }
            sb.Append(text);
        }
        return sb.ToString().Trim();
    }

    static bool NeedsSpaceBetween(char left, char right) =>
        !(IsCjkOrFullwidth(left) && IsCjkOrFullwidth(right));

    static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    static bool IsCjkOrFullwidth(char c) =>
        c is >= '　' and <= 'ヿ'
        or >= '㐀' and <= '䶿'
        or >= '一' and <= '鿿'
        or >= '豈' and <= '﫿'
        or >= '！' and <= '･';

    /// <summary>采样文本框外围 2–4px 像素，取中位数恢复真实底色，并判断是否需要半透明柔和底块。</summary>
    internal static (Color Background, Color Foreground, bool Textured) SampleBlockColors(
        CapturedImage source, Rect bounds)
    {
        var w = source.Width;
        var h = source.Height;
        var stride = source.Stride;
        var pixels = source.Pixels;

        var left = Math.Clamp((int)Math.Floor(bounds.Left), 0, w - 1);
        var top = Math.Clamp((int)Math.Floor(bounds.Top), 0, h - 1);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), left, w - 1);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), top, h - 1);

        var rSamples = new List<byte>(128);
        var gSamples = new List<byte>(128);
        var bSamples = new List<byte>(128);

        void Sample(int x, int y)
        {
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return;
            var offset = y * stride + x * 4;
            bSamples.Add(pixels[offset]);
            gSamples.Add(pixels[offset + 1]);
            rSamples.Add(pixels[offset + 2]);
        }

        var stepX = Math.Max(1, (right - left) / 28);
        var stepY = Math.Max(1, (bottom - top) / 16);
        foreach (var ring in new[] { 2, 4 })
        {
            var yTop = Math.Max(0, top - ring);
            var yBot = Math.Min(h - 1, bottom + ring);
            for (var x = Math.Max(0, left - ring); x <= Math.Min(w - 1, right + ring); x += stepX)
            {
                Sample(x, yTop);
                Sample(x, yBot);
            }
            var xLeft = Math.Max(0, left - ring);
            var xRight = Math.Min(w - 1, right + ring);
            for (var y = top; y <= bottom; y += stepY)
            {
                Sample(xLeft, y);
                Sample(xRight, y);
            }
        }

        if (rSamples.Count == 0)
            return (Color.FromArgb(245, 255, 255, 255), Color.FromRgb(20, 23, 31), false);

        rSamples.Sort();
        gSamples.Sort();
        bSamples.Sort();
        var mid = rSamples.Count / 2;
        var q1 = rSamples.Count / 4;
        var q3 = (rSamples.Count * 3) / 4;
        var spread = (rSamples[q3] - rSamples[q1]) + (gSamples[q3] - gSamples[q1]) + (bSamples[q3] - bSamples[q1]);
        var textured = spread > 45;

        var r = rSamples[mid];
        var g = gSamples[mid];
        var b = bSamples[mid];
        var luma = 0.299 * r + 0.587 * g + 0.114 * b;
        var fg = luma >= 140 ? Color.FromRgb(20, 23, 31) : Color.FromRgb(243, 246, 250);
        // 纯色背景使用完全不透明底块，彻底消除原文高对比笔画的透底残影；纹理/渐变背景保留微透明融合。
        var alpha = (byte)(textured ? 244 : 255);
        return (Color.FromArgb(alpha, r, g, b), fg, textured);
    }

    /// <summary>在原图物理像素上纯本地渲染覆层译图（96 DPI 1:1 映射，不受显示器缩放模糊影响）。</summary>
    public static CapturedImage RenderOverlay(CapturedImage source, IReadOnlyList<TranslatedImageBlock> blocks)
    {
        if (blocks.Count == 0) return source;
        // 所有段落译文均为空或与原文实质一致时，直接返回原图，避免无意义位图重编码与像素损耗。
        var hasDrawable = false;
        foreach (var b in blocks)
        {
            var t = b.TranslatedText?.Trim();
            if (!string.IsNullOrEmpty(t) && !IsEffectivelyUnchanged(b.SourceText, t))
            {
                hasDrawable = true;
                break;
            }
        }
        if (!hasDrawable) return source;

        var width = source.Width;
        var height = source.Height;
        var baseBitmap = source.ToBitmap();
        var effectiveHeights = blocks.Select(EffectiveLineHeight).ToArray();
        var sortedLineHeights = effectiveHeights.OrderBy(h => h).ToArray();
        var medianLineH = sortedLineHeights[sortedLineHeights.Length / 2];

        var visual = new DrawingVisual();
        TextOptions.SetTextFormattingMode(visual, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(baseBitmap, new Rect(0, 0, width, height));

            for (var i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                var translated = block.TranslatedText?.Trim();
                if (string.IsNullOrEmpty(translated)) continue;
                // 译文与原文完全一致（如纯路径/版本号/专有名词）时保留原图像素，避免无意义重绘糊化。
                if (IsEffectivelyUnchanged(block.SourceText, translated)) continue;

                var lineH = effectiveHeights[i];
                var padX = Math.Clamp(lineH * 0.22, 4, 12);
                var padY = Math.Clamp(lineH * 0.16, 3, 8);
                var cover = ClampRect(new Rect(
                    block.Bounds.Left - padX,
                    block.Bounds.Top - padY,
                    block.Bounds.Width + padX * 2,
                    block.Bounds.Height + padY * 2), width, height);

                var (bgColor, fgColor, textured) = SampleBlockColors(source, block.Bounds);
                var innerPadX = Math.Clamp(lineH * 0.16, 3, 8);
                var innerPadY = Math.Clamp(lineH * 0.10, 2, 5);

                var singleLineSource = block.LineCount <= 1 && block.Bounds.Height <= Math.Max(block.LineHeight, 10) * 1.55;
                var isHeading = singleLineSource
                    && (lineH >= 27
                        || (blocks.Count >= 2 && lineH >= medianLineH * 1.22)
                        || EndsWithLeadInColon(block.SourceText));
                // 同一截图内的同级正文段（行高相差 <= 18%）统一基准行高，保证相邻条目/段落字号一致不跳变。
                var fontBasisLineH = !isHeading && Math.Abs(lineH - medianLineH) <= medianLineH * 0.18
                    ? medianLineH
                    : lineH;
                var (formatted, finalCover) = FitTextInCover(
                    translated, cover, fontBasisLineH, fgColor, width, height, innerPadX, innerPadY,
                    singleLineSource, isHeading,
                    NextBlockTopBelow(blocks, i, cover),
                    NextBlockLeftRightOf(blocks, i, cover));

                var radius = Math.Clamp(lineH * 0.18, 3, 7);
                var bgBrush = new SolidColorBrush(bgColor);
                bgBrush.Freeze();
                Pen? borderPen = null;
                if (textured)
                {
                    var stroke = fgColor.R > 128
                        ? Color.FromArgb(42, 255, 255, 255)
                        : Color.FromArgb(36, 20, 23, 31);
                    var strokeBrush = new SolidColorBrush(stroke);
                    strokeBrush.Freeze();
                    borderPen = new Pen(strokeBrush, 1);
                    borderPen.Freeze();
                }

                dc.DrawRoundedRectangle(bgBrush, borderPen, finalCover, radius, radius);

                // 严格裁剪在底块内，杜绝任何极端长文溢出覆盖邻近区域。
                var clipRect = new Rect(
                    finalCover.Left + innerPadX,
                    finalCover.Top + innerPadY,
                    Math.Max(1, finalCover.Width - innerPadX * 2),
                    Math.Max(1, finalCover.Height - innerPadY * 2));
                dc.PushClip(new RectangleGeometry(clipRect));
                try
                {
                    double textY;
                    if (formatted.Height < clipRect.Height)
                    {
                        var slack = clipRect.Height - formatted.Height;
                        textY = singleLineSource
                            ? clipRect.Top + slack * 0.5
                            : clipRect.Top + Math.Min(slack * 0.4, lineH * 0.3);
                    }
                    else
                    {
                        textY = clipRect.Top;
                    }
                    dc.DrawText(formatted, new Point(clipRect.Left, textY));
                }
                finally
                {
                    dc.Pop();
                }
            }
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var stride = width * 4;
        var outputPixels = new byte[stride * height];
        rtb.CopyPixels(outputPixels, stride, 0);
        return new CapturedImage(width, height, outputPixels);
    }

    internal static double EffectiveLineHeight(TranslatedImageBlock block)
    {
        var raw = Math.Max(10.0, block.LineHeight);
        if (block.LineCount >= 2 && block.Bounds.Height > 0)
        {
            var avgPerLine = block.Bounds.Height / block.LineCount;
            if (raw > avgPerLine * 1.30) return Math.Max(10.0, avgPerLine);
        }
        return raw;
    }

    internal static double TargetFontSize(string translated, double effectiveLineH, bool isHeading)
    {
        var cjk = IsCjkHeavy(translated);
        var ratio = cjk
            ? (isHeading ? 0.74 : 0.68)
            : (isHeading ? 0.76 : 0.70);
        var floor = effectiveLineH < 17 ? Math.Max(9.0, effectiveLineH * 0.66) : 11.0;
        return Math.Clamp(effectiveLineH * ratio, floor, 46.0);
    }

    static bool IsCjkHeavy(string text)
    {
        int cjk = 0, letters = 0;
        foreach (var c in text)
        {
            if (IsCjkOrFullwidth(c)) { cjk++; letters++; }
            else if (char.IsLetter(c)) letters++;
        }
        return letters > 0 && cjk * 3 >= letters;
    }

    static double NextBlockTopBelow(IReadOnlyList<TranslatedImageBlock> blocks, int currentIndex, Rect cover)
    {
        var limit = double.PositiveInfinity;
        for (var j = 0; j < blocks.Count; j++)
        {
            if (j == currentIndex) continue;
            var other = blocks[j].Bounds;
            if (other.Top < cover.Bottom - 2) continue;
            var overlapX = Math.Min(cover.Right, other.Right) - Math.Max(cover.Left, other.Left);
            if (overlapX <= 0) continue;
            if (other.Top - 2 < limit) limit = other.Top - 2;
        }
        return limit;
    }

    static double NextBlockLeftRightOf(IReadOnlyList<TranslatedImageBlock> blocks, int currentIndex, Rect cover)
    {
        var limit = double.PositiveInfinity;
        for (var j = 0; j < blocks.Count; j++)
        {
            if (j == currentIndex) continue;
            var other = blocks[j].Bounds;
            if (other.Left < cover.Right - 2) continue;
            var overlapY = Math.Min(cover.Bottom, other.Bottom) - Math.Max(cover.Top, other.Top);
            if (overlapY <= 0) continue;
            if (other.Left - 4 < limit) limit = other.Left - 4;
        }
        return limit;
    }

    static (FormattedText Formatted, Rect FinalCover) FitTextInCover(
        string text, Rect cover, double lineHeight, Color fgColor,
        int imageWidth, int imageHeight, double innerPadX, double innerPadY,
        bool singleLineSource, bool isHeading, double nextBlockTop, double nextBlockRight)
    {
        var fgBrush = new SolidColorBrush(fgColor);
        fgBrush.Freeze();
        var typeface = new Typeface(OverlayFontFamily, FontStyles.Normal,
            isHeading ? FontWeights.SemiBold : FontWeights.Normal,
            FontStretches.Normal);

        // 以原文字号比例为基准（targetFont）绝不逆向放大充塞空白，仅在译文更长时适度缩小或安全微扩底块。
        var targetFont = TargetFontSize(text, lineHeight, isHeading);
        var minFont = Math.Min(targetFont, Math.Clamp(lineHeight * 0.44, 9.0, 12.0));
        var lineSpacing = singleLineSource ? 1.24 : 1.34;

        FormattedText Build(double size, double availW, double? maxHeight)
        {
            var ft = new FormattedText(
                text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, size, fgBrush, 1.0)
            {
                MaxTextWidth = Math.Max(12, availW),
                LineHeight = size * lineSpacing,
                Trimming = TextTrimming.CharacterEllipsis,
            };
            if (maxHeight is { } mh && mh > 0) ft.MaxTextHeight = Math.Max(size * lineSpacing, mh);
            return ft;
        }

        (double Size, bool Fits) SearchFit(Rect box)
        {
            var availW = Math.Max(12, box.Width - innerPadX * 2);
            var availH = Math.Max(12, box.Height - innerPadY * 2);
            var atTarget = Build(targetFont, availW, null);
            if (atTarget.Height <= availH + 0.8 && atTarget.WidthIncludingTrailingWhitespace <= availW + 1.0)
                return (targetFont, true);

            var checkMin = Build(minFont, availW, null);
            if (checkMin.Height > availH + 1) return (minFont, false);

            var lo = minFont;
            var hi = targetFont;
            var best = minFont;
            for (var iter = 0; iter < 8; iter++)
            {
                var mid = (lo + hi) * 0.5;
                var probe = Build(mid, availW, null);
                if (probe.Height <= availH + 0.5 && probe.WidthIncludingTrailingWhitespace <= availW + 1.0)
                {
                    best = mid;
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }
            return (best, true);
        }

        var (size, fits) = SearchFit(cover);
        var finalCover = cover;

        // 译文显著长于原文导致放不下或被迫过度缩小时，在不侵占右/下方邻块前提下适度放宽底块，保证可读性。
        var comfortableMin = Math.Max(minFont, targetFont * 0.82);
        if (!fits || size < comfortableMin)
        {
            var maxBottom = Math.Min(imageHeight, double.IsPositiveInfinity(nextBlockTop) ? imageHeight : nextBlockTop);
            var maxRight = Math.Min(imageWidth, double.IsPositiveInfinity(nextBlockRight) ? imageWidth : nextBlockRight);
            var extraH = Math.Min(Math.Max(0, maxBottom - cover.Bottom), Math.Max(cover.Height * 0.45, lineHeight * 1.2));
            var extraW = Math.Min(Math.Max(0, maxRight - cover.Right), Math.Max(cover.Width * 0.22, lineHeight * 2.2));
            if (extraH > 1 || extraW > 1)
            {
                var expanded = ClampRect(new Rect(cover.Left, cover.Top, cover.Width + extraW, cover.Height + extraH),
                    imageWidth, imageHeight);
                var (expandedSize, expandedFits) = SearchFit(expanded);
                if (expandedFits && (!fits || expandedSize > size + 0.6))
                {
                    finalCover = expanded;
                    size = expandedSize;
                    fits = true;
                }
            }
        }

        var finalAvailW = Math.Max(12, finalCover.Width - innerPadX * 2);
        var finalAvailH = Math.Max(12, finalCover.Height - innerPadY * 2);
        if (!fits)
        {
            // 极端窄小区域的最后防线：允许微降至 8.5px 并启用省略号裁剪，绝不溢出。
            size = Math.Max(8.5, Math.Min(size, minFont));
            return (Build(size, finalAvailW, finalAvailH), finalCover);
        }

        return (Build(size, finalAvailW, finalAvailH), finalCover);
    }

    static Rect ClampRect(Rect rect, int maxWidth, int maxHeight)
    {
        var left = Math.Clamp(rect.Left, 0, Math.Max(0, maxWidth - 1));
        var top = Math.Clamp(rect.Top, 0, Math.Max(0, maxHeight - 1));
        var right = Math.Clamp(rect.Right, left + 1, maxWidth);
        var bottom = Math.Clamp(rect.Bottom, top + 1, maxHeight);
        return new Rect(left, top, right - left, bottom - top);
    }
}
