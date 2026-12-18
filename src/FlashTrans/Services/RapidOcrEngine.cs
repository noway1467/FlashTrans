// PP-OCR 流程参考 RapidAI/RapidOCR 与 BobLd/RapidOcrNet 4.1.0（Apache-2.0）。
// 本文件将图像处理改为紧排 BGRA32 的纯 C# 实现；来源与许可见 Assets/licenses/RapidOcrNet.txt。
using System.Buffers;
using System.IO;
using System.Text;
using Clipper2Lib;
using FlashTrans.Interop;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FlashTrans.Services;

/// <summary>只使用随包的 v6 模型，检测、方向分类和识别全程在本机执行。</summary>
internal sealed class RapidOcrEngine : IDisposable
{
    internal readonly record struct PixelPoint(float X, float Y);
    internal sealed record TextBlock(string Text, PixelPoint[] BoxPoints);

    readonly InferenceSession _detector;
    readonly InferenceSession _classifier;
    readonly InferenceSession _recognizer;
    readonly string[] _keys;
    readonly int _clsWidth;
    readonly int _clsHeight;
    static readonly float[] NormLut = BuildNormLut();

    static float[] BuildNormLut()
    {
        var lut = new float[256];
        for (var i = 0; i < lut.Length; i++) lut[i] = (i - 127.5f) * (1f / 127.5f);
        return lut;
    }

    public RapidOcrEngine(string directory)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_EXTENDED,
            // 推理期保留 CPU Arena 与 MemoryPattern 保证速度，配合 RunOptions 每次推理后自动收缩 Arena 归还峰值内存。
            EnableCpuMemArena = true,
            EnableMemoryPattern = true,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount, 1, 4),
        };
        _detector = new InferenceSession(Path.Combine(directory, "PP-OCRv6_det_tiny.onnx"), options);
        try
        {
            _classifier = new InferenceSession(Path.Combine(directory, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"), options);
            try
            {
                _recognizer = new InferenceSession(Path.Combine(directory, "PP-OCRv6_rec_small.onnx"), options);
                try
                {
                    _keys = ["#", .. File.ReadAllLines(Path.Combine(directory, "ppocrv6_small_dict.txt"), Encoding.UTF8), " "];
                    var dimensions = _classifier.InputMetadata.Values.First().Dimensions;
                    _clsHeight = dimensions[2] > 0 ? dimensions[2] : 48;
                    _clsWidth = dimensions[3] > 0 ? dimensions[3] : 192;
                }
                catch { _recognizer.Dispose(); throw; }
            }
            catch { _classifier.Dispose(); throw; }
        }
        catch { _detector.Dispose(); throw; }
    }

    public IReadOnlyList<TextBlock> Detect(CapturedImage original, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (original.Width < 2 || original.Height < 2 || !original.HasVisibleContent())
            return [];

        var minSide = Math.Min(original.Width, original.Height);
        var maxSide = Math.Max(original.Width, original.Height);
        var isSmallCrop = minSide < 96 || (maxSide < 260 && minSide < 140);

        if (isSmallCrop)
        {
            // 先保留原始锐利像素 + 32 对齐的同底色留白（避免对 10–12px 细笔画做二次插值模糊）。
            var padded = DetectWithPadding(original, 1, ct);
            if (padded.Count > 0) return padded;

            var strongerScale = SafeUpscale(original, Math.Clamp((int)Math.Ceiling(64d / Math.Max(1, minSide)), 2, 3));
            if (strongerScale > 1)
            {
                padded = DetectWithPadding(original, strongerScale, ct);
                if (padded.Count > 0) return padded;
            }

            // 极小单行紧裁切（按钮/单词/标签）若检测器仍漏检，则直接走单行识别通道补救。
            if (original.Height <= 96 && original.Width <= 720 && original.Width >= 8 && original.Height >= 8)
            {
                var direct = RecognizeSingleLineDirect(original, ct);
                if (direct is not null) return [direct];
            }
            return [];
        }

        var primary = DetectCore(original, ct);
        if (primary.Count > 0) return primary;

        var retry = DetectWithPadding(original, 1, ct);
        if (retry.Count > 0) return retry;

        if (minSide < 220)
        {
            var upscaled = SafeUpscale(original, 2);
            if (upscaled > 1) return DetectWithPadding(original, upscaled, ct);
        }
        return [];
    }

    static int SafeUpscale(CapturedImage image, int desired)
    {
        var maxSide = Math.Max(image.Width, image.Height);
        if (maxSide <= 0) return 1;
        return Math.Clamp(desired, 1, Math.Max(1, 1600 / maxSide));
    }

    static int Align32Up(int value) => Math.Max(32, ((value + 31) / 32) * 32);

    IReadOnlyList<TextBlock> DetectWithPadding(CapturedImage original, int upscale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var work = upscale > 1
            ? original.ScaleUpForOcr(original.Height * upscale, upscale, 1600)
            : original;
        var actualScale = (float)work.Width / Math.Max(1, original.Width);
        // 凑齐精确 32 像素倍数画布，让 DetectCore 内 Align32 零缩放直通，完全保留原始清晰笔画。
        var minPadX = Math.Clamp(Math.Max(work.Width / 2, 48), 48, 128);
        var minPadY = Math.Clamp(Math.Max(work.Height, (224 - work.Height) / 2), 48, 144);
        var targetW = Align32Up(work.Width + minPadX * 2);
        var targetH = Align32Up(work.Height + minPadY * 2);
        var padLeft = (targetW - work.Width) / 2;
        var padRight = targetW - work.Width - padLeft;
        var padTop = (targetH - work.Height) / 2;
        var padBottom = targetH - work.Height - padTop;
        var padded = work.PadForOcrEdges(padLeft, padTop, padRight, padBottom);

        var detected = DetectCore(padded, ct);
        if (detected.Count == 0) return [];

        var mapped = new List<TextBlock>(detected.Count);
        foreach (var block in detected)
        {
            var pts = block.BoxPoints.Select(p => new PixelPoint(
                Math.Clamp(MathF.Round((p.X - padLeft) / actualScale), 0, original.Width),
                Math.Clamp(MathF.Round((p.Y - padTop) / actualScale), 0, original.Height))).ToArray();
            var w = pts.Max(p => p.X) - pts.Min(p => p.X);
            var h = pts.Max(p => p.Y) - pts.Min(p => p.Y);
            if (w < 2 || h < 2) continue;
            mapped.Add(new TextBlock(block.Text, pts));
        }
        return mapped;
    }

    IReadOnlyList<TextBlock> DetectCore(CapturedImage original, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // PPOCRv6 = PythonCompat：无外围 padding、无固定 ImgResize；先约束 30..2000，
        // 再对超宽文字补同底色上下留白（比例 8），最后将检测短边提升到 736 并做 32 对齐。
        var width = original.Width;
        var height = original.Height;
        var longest = Math.Max(width, height);
        if (longest > 2000)
        {
            var ratio = 2000f / longest;
            width = (int)(width * ratio);
            height = (int)(height * ratio);
        }
        var shortest = Math.Min(width, height);
        if (shortest < 30)
        {
            var ratio = 30f / Math.Max(1, shortest);
            width = (int)(width * ratio);
            height = (int)(height * ratio);
        }
        width = Align32(width);
        height = Align32(height);
        var bounded = Resize(original, width, height, ct);
        var paddingTop = 0;
        var image = bounded;
        if ((float)width / height > 8 || height <= 32)
        {
            var targetPad = Math.Abs(Math.Max(width / 8, 32) * 2 - height) / 2;
            if (targetPad > 0)
            {
                image = bounded.PadForOcrEdges(0, targetPad, 0, targetPad);
                paddingTop = (image.Height - bounded.Height) / 2;
            }
        }
        var scale = Math.Max(1f, 736f / Math.Min(image.Width, image.Height));
        var detWidth = Align32((int)(image.Width * scale));
        var detHeight = Align32((int)(image.Height * scale));
        using var detection = RunNormalized(_detector, Resize(image, detWidth, detHeight, ct), ct);
        var prediction = TensorSpan(detection.First().AsTensor<float>());
        if (prediction.Length != checked(detWidth * detHeight))
            throw new InvalidDataException("检测模型返回了不匹配的像素尺寸。");

        var boxes = DetectBoxes(prediction, detWidth, detHeight, image.Width, image.Height, ct);
        var result = new List<TextBlock>(boxes.Count);
        foreach (var box in boxes)
        {
            ct.ThrowIfCancellationRequested();
            var crop = PerspectiveCrop(image, box, ct);
            var (text, avgScore, characters) = RecognizeCrop(crop, ct);
            if (characters == 0 || avgScore < 0.5f) continue;
            var boundRatioW = (float)original.Width / bounded.Width;
            var boundRatioH = (float)original.Height / bounded.Height;
            var mapped = box.Select(p => new PixelPoint(
                Math.Clamp(MathF.Round(p.X * boundRatioW), 0, original.Width),
                Math.Clamp(MathF.Round((p.Y - paddingTop) * boundRatioH), 0, original.Height))).ToArray();
            result.Add(new TextBlock(text, mapped));
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    (string Text, float AvgScore, int Characters) RecognizeCrop(CapturedImage crop, CancellationToken ct)
    {
        if (crop.Height >= crop.Width * 1.5) crop = crop.RotateForOcr(true);
        var clsWidth = Math.Max(1, Math.Min(_clsWidth, (int)Math.Ceiling((float)_clsHeight * crop.Width / crop.Height)));
        var clsImage = Resize(crop, clsWidth, _clsHeight, ct);
        using (var classification = RunNormalized(_classifier, clsImage, ct, _clsWidth, 128))
        {
            var scores = TensorSpan(classification.First().AsTensor<float>());
            if (scores[1] > scores[0] && scores[1] >= 0.9f) crop = Rotate180(crop);
        }

        // 识别模型使用动态宽度；4.1.0 并没有补到固定 320 宽，不能挤压长公式。
        var recWidth = Math.Max(1, (int)(crop.Width * (48f / crop.Height)));
        using var recognition = RunNormalized(_recognizer, Resize(crop, recWidth, 48, ct), ct);
        var tensor = recognition.First().AsTensor<float>();
        var steps = tensor.Dimensions[1];
        var columns = tensor.Dimensions[2];
        if (columns != _keys.Length)
            throw new InvalidDataException("识别模型与词表的字符数不一致。");
        var probabilities = TensorSpan(tensor);
        var text = new StringBuilder();
        var lastIndex = 0;
        var scoreSum = 0f;
        var characters = 0;
        for (var step = 0; step < steps; step++)
        {
            var index = 0;
            var score = float.NegativeInfinity;
            var offset = step * columns;
            for (var column = 0; column < columns; column++)
            {
                if (probabilities[offset + column] <= score) continue;
                score = probabilities[offset + column];
                index = column;
            }
            if (index > 0 && index != lastIndex)
            {
                text.Append(_keys[index]);
                scoreSum += score;
                characters++;
            }
            lastIndex = index;
        }
        return (text.ToString(), characters == 0 ? 0f : scoreSum / characters, characters);
    }

    TextBlock? RecognizeSingleLineDirect(CapturedImage original, CancellationToken ct)
    {
        var (left, top, right, bottom) = EstimateForegroundBounds(original);
        var cropW = Math.Max(1, right - left);
        var cropH = Math.Max(1, bottom - top);
        var cropped = CropRegion(original, left, top, cropW, cropH);
        var padded = cropped.PadForOcr(4);
        var (text, avgScore, characters) = RecognizeCrop(padded, ct);
        var trimmed = text.Trim();
        if (characters == 0 || avgScore < 0.62f || string.IsNullOrEmpty(trimmed) || !trimmed.Any(char.IsLetterOrDigit))
            return null;
        return new TextBlock(trimmed,
        [
            new PixelPoint(left, top),
            new PixelPoint(right, top),
            new PixelPoint(right, bottom),
            new PixelPoint(left, bottom),
        ]);
    }

    static (int Left, int Top, int Right, int Bottom) EstimateForegroundBounds(CapturedImage image)
    {
        var w = image.Width;
        var h = image.Height;
        var bVals = new List<byte>(64);
        var gVals = new List<byte>(64);
        var rVals = new List<byte>(64);
        void AddEdge(int x, int y)
        {
            var i = y * image.Stride + x * 4;
            bVals.Add(image.Pixels[i]);
            gVals.Add(image.Pixels[i + 1]);
            rVals.Add(image.Pixels[i + 2]);
        }
        for (var x = 0; x < w; x++) { AddEdge(x, 0); AddEdge(x, h - 1); }
        for (var y = 0; y < h; y++) { AddEdge(0, y); AddEdge(w - 1, y); }
        bVals.Sort(); gVals.Sort(); rVals.Sort();
        var mid = bVals.Count / 2;
        int bgB = bVals[mid], bgG = gVals[mid], bgR = rVals[mid];

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            var row = y * image.Stride;
            for (var x = 0; x < w; x++)
            {
                var i = row + x * 4;
                var diff = Math.Abs(image.Pixels[i] - bgB)
                         + Math.Abs(image.Pixels[i + 1] - bgG)
                         + Math.Abs(image.Pixels[i + 2] - bgR);
                if (diff < 45) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX <= minX || maxY <= minY) return (0, 0, w, h);
        var pad = Math.Clamp(Math.Min(w, h) / 10, 2, 5);
        return (Math.Max(0, minX - pad), Math.Max(0, minY - pad),
            Math.Min(w, maxX + 1 + pad), Math.Min(h, maxY + 1 + pad));
    }

    static CapturedImage CropRegion(CapturedImage image, int left, int top, int width, int height)
    {
        if (left == 0 && top == 0 && width == image.Width && height == image.Height) return image;
        var stride = width * 4;
        var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        for (var y = 0; y < height; y++)
            Buffer.BlockCopy(image.Pixels, (top + y) * image.Stride + left * 4, pixels, y * stride, stride);
        return new CapturedImage(width, height, pixels);
    }

    static ReadOnlySpan<float> TensorSpan(Tensor<float> tensor)
        => tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray();

    /// <summary>直接用池化浮点缓冲组装输入张量并同步推理，推理完立即归还缓冲，消除每帧数十 MB LOH 分配。</summary>
    static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> RunNormalized(InferenceSession session,
        CapturedImage image, CancellationToken ct, int paddedWidth = 0, byte padding = 0)
    {
        ct.ThrowIfCancellationRequested();
        var width = paddedWidth > 0 ? paddedWidth : image.Width;
        var height = image.Height;
        var plane = checked(width * height);
        var total = checked(plane * 3);
        var buffer = ArrayPool<float>.Shared.Rent(total);
        try
        {
            var data = buffer.AsSpan(0, total);
            var lut = NormLut;
            if (width > image.Width) data.Fill(lut[padding]);
            // RapidOcrNet 对 Bgra8888 直接读取前三个字节，三个模型实际输入都是 BGR。
            var pixels = image.Pixels;
            var srcStride = image.Stride;
            var imgW = image.Width;
            var plane1 = plane;
            var plane2 = plane * 2;
            for (var y = 0; y < height; y++)
            {
                var srcRow = y * srcStride;
                var dstRow = y * width;
                for (var x = 0; x < imgW; x++)
                {
                    var src = srcRow + x * 4;
                    var dst = dstRow + x;
                    data[dst] = lut[pixels[src]];
                    data[plane1 + dst] = lut[pixels[src + 1]];
                    data[plane2 + dst] = lut[pixels[src + 2]];
                }
            }

            var tensor = new DenseTensor<float>(buffer.AsMemory(0, total), new[] { 1, 3, height, width });
            using var options = new RunOptions();
            // 每次推理结束立即收缩 CPU 内存池，既保持推理速度又不让大尺寸截图的中间张量永久驻留内存。
            options.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", "cpu:0");
            using var cancel = ct.Register(() => options.Terminate = true);
            try
            {
                return session.Run([NamedOnnxValue.CreateFromTensor(session.InputNames[0], tensor)], session.OutputNames, options);
            }
            catch (OnnxRuntimeException ex) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("本地 OCR 已取消。", ex, ct);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    static int Align32(int value) => Math.Max(32, (int)Math.Round(value / 32d) * 32);

    static CapturedImage Rotate180(CapturedImage image)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(image.Pixels.Length);
        for (var offset = 0; offset < pixels.Length; offset += 4)
            Buffer.BlockCopy(image.Pixels, offset, pixels, pixels.Length - offset - 4, 4);
        return new CapturedImage(image.Width, image.Height, pixels);
    }

    static float Mitchell(float distance)
    {
        var x = MathF.Abs(distance);
        if (x < 1) return (7 * x * x * x - 12 * x * x + 16f / 3) / 6;
        if (x < 2) return (-7f / 3 * x * x * x + 12 * x * x - 20 * x + 32f / 3) / 6;
        return 0;
    }

    static CapturedImage Resize(CapturedImage image, int width, int height, CancellationToken ct)
    {
        if (width == image.Width && height == image.Height) return image;
        var srcW = image.Width;
        var srcH = image.Height;
        var srcStride = image.Stride;
        var srcPixels = image.Pixels;
        var pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        // 两次可分离卷积保留浮点中间结果，最后才量化，匹配 Skia 的 Mitchell 采样。
        // 预计算水平/垂直 4 点 Mitchell 权重并按行主序访问，复用池化浮点缓冲减少 LOH 分配。
        var xIndices = ArrayPool<int>.Shared.Rent(checked(width * 4));
        var xWeights = ArrayPool<float>.Shared.Rent(checked(width * 4));
        var horizontalLen = checked(width * srcH * 3);
        var horizontal = ArrayPool<float>.Shared.Rent(horizontalLen);
        try
        {
            var maxSrcX = srcW - 1;
            for (var x = 0; x < width; x++)
            {
                var sourceX = (x + 0.5f) * srcW / width - 0.5f;
                var start = (int)MathF.Floor(sourceX) - 1;
                var k = x * 4;
                for (var sample = 0; sample < 4; sample++)
                {
                    xIndices[k + sample] = Math.Clamp(start + sample, 0, maxSrcX) * 4;
                    xWeights[k + sample] = Mitchell(sourceX - (start + sample));
                }
            }

            var hRowStride = width * 3;
            for (var y = 0; y < srcH; y++)
            {
                ct.ThrowIfCancellationRequested();
                var srcRow = y * srcStride;
                var dstRow = y * hRowStride;
                for (var x = 0; x < width; x++)
                {
                    var k = x * 4;
                    var i0 = srcRow + xIndices[k];
                    var i1 = srcRow + xIndices[k + 1];
                    var i2 = srcRow + xIndices[k + 2];
                    var i3 = srcRow + xIndices[k + 3];
                    var w0 = xWeights[k];
                    var w1 = xWeights[k + 1];
                    var w2 = xWeights[k + 2];
                    var w3 = xWeights[k + 3];
                    var dst = dstRow + x * 3;
                    horizontal[dst] = srcPixels[i0] * w0 + srcPixels[i1] * w1 + srcPixels[i2] * w2 + srcPixels[i3] * w3;
                    horizontal[dst + 1] = srcPixels[i0 + 1] * w0 + srcPixels[i1 + 1] * w1 + srcPixels[i2 + 1] * w2 + srcPixels[i3 + 1] * w3;
                    horizontal[dst + 2] = srcPixels[i0 + 2] * w0 + srcPixels[i1 + 2] * w1 + srcPixels[i2 + 2] * w2 + srcPixels[i3 + 2] * w3;
                }
            }

            var maxSrcY = srcH - 1;
            for (var y = 0; y < height; y++)
            {
                ct.ThrowIfCancellationRequested();
                var sourceY = (y + 0.5f) * srcH / height - 0.5f;
                var start = (int)MathF.Floor(sourceY) - 1;
                var r0 = Math.Clamp(start, 0, maxSrcY) * hRowStride;
                var r1 = Math.Clamp(start + 1, 0, maxSrcY) * hRowStride;
                var r2 = Math.Clamp(start + 2, 0, maxSrcY) * hRowStride;
                var r3 = Math.Clamp(start + 3, 0, maxSrcY) * hRowStride;
                var wy0 = Mitchell(sourceY - start);
                var wy1 = Mitchell(sourceY - (start + 1));
                var wy2 = Mitchell(sourceY - (start + 2));
                var wy3 = Mitchell(sourceY - (start + 3));

                var dstRow = y * width * 4;
                for (var x = 0; x < width; x++)
                {
                    var c = x * 3;
                    var dst = dstRow + x * 4;
                    var b = horizontal[r0 + c] * wy0 + horizontal[r1 + c] * wy1 + horizontal[r2 + c] * wy2 + horizontal[r3 + c] * wy3;
                    var g = horizontal[r0 + c + 1] * wy0 + horizontal[r1 + c + 1] * wy1 + horizontal[r2 + c + 1] * wy2 + horizontal[r3 + c + 1] * wy3;
                    var r = horizontal[r0 + c + 2] * wy0 + horizontal[r1 + c + 2] * wy1 + horizontal[r2 + c + 2] * wy2 + horizontal[r3 + c + 2] * wy3;
                    pixels[dst] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                    pixels[dst + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                    pixels[dst + 2] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                    pixels[dst + 3] = 255;
                }
            }
            return new CapturedImage(width, height, pixels);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(horizontal);
            ArrayPool<float>.Shared.Return(xWeights);
            ArrayPool<int>.Shared.Return(xIndices);
        }
    }

    static List<PixelPoint[]> DetectBoxes(ReadOnlySpan<float> prediction, int width, int height,
        int sourceWidth, int sourceHeight, CancellationToken ct)
    {
        var mask = ArrayPool<int>.Shared.Rent(prediction.Length);
        Array.Clear(mask, 0, prediction.Length);
        try
        {
            // DBNet 的 3×3 膨胀只在命中前景概率（> 0.3）的像素上展开邻域，结果与逐像素扫 3×3 完全等价且大幅减少背景读取。
            var maxY = height - 2;
            var maxX = width - 2;
            for (var sy = 0; sy < height; sy++)
            {
                ct.ThrowIfCancellationRequested();
                var row = sy * width;
                var y0 = Math.Max(1, sy - 1);
                var y1 = Math.Min(maxY, sy + 1);
                for (var sx = 0; sx < width; sx++)
                {
                    if (prediction[row + sx] <= 0.3f) continue;
                    var x0 = Math.Max(1, sx - 1);
                    var x1 = Math.Min(maxX, sx + 1);
                    for (var y = y0; y <= y1; y++)
                    {
                        var dstRow = y * width;
                        for (var x = x0; x <= x1; x++) mask[dstRow + x] = 1;
                    }
                }
            }
            var boxes = new List<PixelPoint[]>();
            foreach (var contour in FindContours(mask, width, height))
            {
                ct.ThrowIfCancellationRequested();
                if (contour.Length < 3) continue;
                var box = MiniBox(contour, out var minEdge);
                if (minEdge < 3 || box.Length != 4) continue;
                if (BoxScore(contour, prediction, width, height) < 0.5) continue;
                var path = new Path64(box.Select(p => new Point64(p.X, p.Y)));
                var perimeter = 0d;
                var signedArea = 0f;
                for (var i = 0; i < 4; i++)
                {
                    var next = box[(i + 1) % 4];
                    var dx = (double)next.X - box[i].X;
                    var dy = (double)next.Y - box[i].Y;
                    perimeter += Math.Sqrt(dx * dx + dy * dy);
                    signedArea += (next.X - box[i].X) * (next.Y + box[i].Y) / 2f;
                }
                var offset = new ClipperOffset();
                offset.AddPath(path, JoinType.Round, EndType.Polygon);
                var expanded = new Paths64();
                offset.Execute(MathF.Abs(signedArea) * 1.6f / perimeter, expanded);
                if (expanded.Count == 0) continue;
                box = MiniBox(expanded[0].Select(p => new PixelPoint(p.X, p.Y)).ToArray(), out minEdge);
                if (minEdge < 5 || box.Length != 4) continue;
                boxes.Add(box.Select(p => new PixelPoint(
                    Math.Clamp((int)(p.X / ((float)width / sourceWidth)), 0, sourceWidth),
                    Math.Clamp((int)(p.Y / ((float)height / sourceHeight)), 0, sourceHeight))).ToArray());
            }
            var ordered = boxes.OrderBy(b => b[0].Y).ToArray();
            var line = 0;
            var tagged = new List<(PixelPoint[] Box, int Line)>();
            for (var i = 0; i < ordered.Length; i++)
            {
                if (i > 0 && ordered[i][0].Y - ordered[i - 1][0].Y >= 10) line++;
                tagged.Add((ordered[i], line));
            }
            return tagged.OrderBy(b => b.Line).ThenBy(b => b.Box[0].X).Select(b => b.Box).ToList();
        }
        finally
        {
            ArrayPool<int>.Shared.Return(mask);
        }
    }

    static double BoxScore(PixelPoint[] contour, ReadOnlySpan<float> prediction, int width, int height)
    {
        var left = Math.Clamp((int)contour.Min(p => p.X), 1, width - 1);
        var right = Math.Clamp((int)contour.Max(p => p.X), 1, width - 1);
        var top = Math.Clamp((int)contour.Min(p => p.Y), 1, height - 1);
        var bottom = Math.Clamp((int)contour.Max(p => p.Y), 1, height - 1);
        double sum = 0;
        var count = 0;
        for (var y = top; y <= bottom; y++)
        {
            for (var x = left; x <= right; x++)
            {
                var inside = false;
                for (var i = 0; i < contour.Length; i++)
                {
                    var a = contour[i];
                    var b = contour[(i + 1) % contour.Length];
                    if ((a.Y > y + 0.5f) != (b.Y > y + 0.5f)
                        && x + 0.5f < (b.X - a.X) * (y + 0.5f - a.Y) / (b.Y - a.Y) + a.X)
                        inside = !inside;
                }
                if (!inside) continue;
                // 4.1.0 的分数图子集以 min-1 为起点；保留这一采样偏移和 8 位量化。
                sum += MathF.Round(prediction[(y - 1) * width + x - 1] * 255f) / 255d;
                count++;
            }
        }
        return count == 0 ? 0 : sum / count;
    }

    static float Distance(PixelPoint a, PixelPoint b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    static float Cross(PixelPoint a, PixelPoint b, PixelPoint c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    static PixelPoint[] MiniBox(PixelPoint[] points, out float minEdge)
    {
        minEdge = 0;
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (sorted.Length < 3) return [];
        var hull = new List<PixelPoint>();
        foreach (var point in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }
        var lowerCount = hull.Count;
        for (var i = sorted.Length - 2; i >= 0; i--)
        {
            while (hull.Count > lowerCount && Cross(hull[^2], hull[^1], sorted[i]) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(sorted[i]);
        }
        hull.RemoveAt(hull.Count - 1);
        var bestArea = float.PositiveInfinity;
        PixelPoint[] best = [];
        for (var i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            var length = Distance(a, b);
            var ux = (b.X - a.X) / length;
            var uy = (b.Y - a.Y) / length;
            var minU = float.PositiveInfinity;
            var maxU = float.NegativeInfinity;
            var minV = float.PositiveInfinity;
            var maxV = float.NegativeInfinity;
            foreach (var p in hull)
            {
                var u = p.X * ux + p.Y * uy;
                var v = -p.X * uy + p.Y * ux;
                minU = Math.Min(minU, u); maxU = Math.Max(maxU, u);
                minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
            }
            var area = (maxU - minU) * (maxV - minV);
            if (area >= bestArea) continue;
            bestArea = area;
            minEdge = Math.Min(maxU - minU, maxV - minV);
            best = [new(minU * ux - minV * uy, minU * uy + minV * ux),
                    new(maxU * ux - minV * uy, maxU * uy + minV * ux),
                    new(maxU * ux - maxV * uy, maxU * uy + maxV * ux),
                    new(minU * ux - maxV * uy, minU * uy + maxV * ux)];
        }
        if (best.Length != 4) return [];
        Array.Sort(best, (a, b) => a.X.CompareTo(b.X));
        var left = best.Take(2).OrderBy(p => p.Y).ToArray();
        var right = best.Skip(2).OrderBy(p => p.Y).ToArray();
        return [left[0], right[0], right[1], left[1]];
    }

    static CapturedImage PerspectiveCrop(CapturedImage image, PixelPoint[] box, CancellationToken ct)
    {
        var width = Math.Max(1, (int)Distance(box[0], box[1]));
        var height = Math.Max(1, (int)Distance(box[0], box[3]));
        var dx1 = box[1].X - box[2].X;
        var dx2 = box[3].X - box[2].X;
        var dx3 = box[0].X - box[1].X + box[2].X - box[3].X;
        var dy1 = box[1].Y - box[2].Y;
        var dy2 = box[3].Y - box[2].Y;
        var dy3 = box[0].Y - box[1].Y + box[2].Y - box[3].Y;
        var denominator = dx1 * dy2 - dx2 * dy1;
        var g = denominator == 0 ? 0 : (dx3 * dy2 - dx2 * dy3) / denominator;
        var h = denominator == 0 ? 0 : (dx1 * dy3 - dx3 * dy1) / denominator;
        var a = box[1].X - box[0].X + g * box[1].X;
        var b = box[3].X - box[0].X + h * box[3].X;
        var d = box[1].Y - box[0].Y + g * box[1].Y;
        var e = box[3].Y - box[0].Y + h * box[3].Y;
        var pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        var left = (int)box.Min(p => p.X);
        var right = Math.Min(image.Width - 1, (int)box.Max(p => p.X) - 1);
        var top = (int)box.Min(p => p.Y);
        var bottom = Math.Min(image.Height - 1, (int)box.Max(p => p.Y) - 1);
        var srcPixels = image.Pixels;
        var srcStride = image.Stride;
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var v = (y + 0.5f) / height;
            var dstRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var u = (x + 0.5f) / width;
                var divisor = g * u + h * v + 1;
                var sx = (a * u + b * v + box[0].X) / divisor - 0.5f;
                var sy = (d * u + e * v + box[0].Y) / divisor - 0.5f;
                var startX = (int)MathF.Floor(sx) - 1;
                var startY = (int)MathF.Floor(sy) - 1;

                var cx0 = Math.Clamp(startX, left, right) * 4;
                var cx1 = Math.Clamp(startX + 1, left, right) * 4;
                var cx2 = Math.Clamp(startX + 2, left, right) * 4;
                var cx3 = Math.Clamp(startX + 3, left, right) * 4;
                var wx0 = Mitchell(sx - startX);
                var wx1 = Mitchell(sx - startX - 1);
                var wx2 = Mitchell(sx - startX - 2);
                var wx3 = Mitchell(sx - startX - 3);

                float accB = 0f, accG = 0f, accR = 0f;
                for (var row = 0; row < 4; row++)
                {
                    var rowBase = Math.Clamp(startY + row, top, bottom) * srcStride;
                    var wy = Mitchell(sy - startY - row);
                    var w0 = wy * wx0;
                    var w1 = wy * wx1;
                    var w2 = wy * wx2;
                    var w3 = wy * wx3;
                    var i0 = rowBase + cx0;
                    var i1 = rowBase + cx1;
                    var i2 = rowBase + cx2;
                    var i3 = rowBase + cx3;
                    accB += srcPixels[i0] * w0 + srcPixels[i1] * w1 + srcPixels[i2] * w2 + srcPixels[i3] * w3;
                    accG += srcPixels[i0 + 1] * w0 + srcPixels[i1 + 1] * w1 + srcPixels[i2 + 1] * w2 + srcPixels[i3 + 1] * w3;
                    accR += srcPixels[i0 + 2] * w0 + srcPixels[i1 + 2] * w1 + srcPixels[i2 + 2] * w2 + srcPixels[i3 + 2] * w3;
                }
                var dst = dstRow + x * 4;
                pixels[dst] = (byte)Math.Clamp((int)MathF.Round(accB), 0, 255);
                pixels[dst + 1] = (byte)Math.Clamp((int)MathF.Round(accG), 0, 255);
                pixels[dst + 2] = (byte)Math.Clamp((int)MathF.Round(accR), 0, 255);
                pixels[dst + 3] = 255;
            }
        }
        return new CapturedImage(width, height, pixels);
    }

    // Suzuki 邻域追踪保留外轮廓，不用连通域的轴对齐框替代旋转检测框。
    static readonly (int X, int Y)[] Neighbors = [(1, 0), (1, -1), (0, -1), (-1, -1), (-1, 0), (-1, 1), (0, 1), (1, 1)];

    static int FindNeighbor(int[] mask, int width, int x, int y, int previousX, int previousY, bool clockwise, int offset)
    {
        var first = Array.IndexOf(Neighbors, (previousX - x, previousY - y));
        for (var step = 0; step < 8; step++)
        {
            var index = clockwise ? (first - step - offset + 16) % 8 : (first + step + offset + 16) % 8;
            var (dx, dy) = Neighbors[index];
            var position = (y + dy) * width + x + dx;
            if (mask[position] != 0) return position;
        }
        return -1;
    }

    static List<PixelPoint[]> FindContours(int[] mask, int width, int height)
    {
        var contours = new List<PixelPoint[]>();
        var border = 1;
        for (var y = 1; y < height - 1; y++)
        {
            for (var x = 1; x < width - 1; x++)
            {
                var position = y * width + x;
                var isOuter = mask[position] == 1 && mask[position - 1] == 0;
                var isHole = !isOuter && mask[position] >= 1 && mask[position + 1] == 0;
                if (!isOuter && !isHole) continue;
                border++;
                var first = FindNeighbor(mask, width, x, y, x + (isHole ? 1 : -1), y, true, 0);
                if (first < 0) { mask[position] = -border; continue; }
                var points = new List<PixelPoint> { new(x, y) };
                var previous = first;
                var current = position;
                while (true)
                {
                    var cx = current % width;
                    var cy = current / width;
                    var next = FindNeighbor(mask, width, cx, cy, previous % width, previous / width, false, 1);
                    if (next < 0) throw new InvalidDataException("检测轮廓邻域不连续。");
                    points.Add(new PixelPoint(next % width, next / width));
                    if (mask[current + 1] == 0) mask[current] = -border;
                    else if (mask[current] == 1) mask[current] = border;
                    if (next == position && current == first) break;
                    previous = current;
                    current = next;
                }
                if (!isHole) contours.Add(Approximate(points.ToArray(), 1));
            }
        }
        return contours;
    }

    static PixelPoint[] Approximate(ReadOnlySpan<PixelPoint> points, float epsilon)
    {
        if (points.Length <= 2) return points.ToArray();
        var a = points[0];
        var b = points[^1];
        var lengthSquared = (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
        var farthest = 0f;
        var split = -1;
        for (var i = 1; i < points.Length - 1; i++)
        {
            var p = points[i];
            var t = lengthSquared == 0 ? 0 : Math.Clamp(((p.X - a.X) * (b.X - a.X) + (p.Y - a.Y) * (b.Y - a.Y)) / lengthSquared, 0, 1);
            var distance = Distance(p, new PixelPoint(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y)));
            if (distance <= farthest) continue;
            farthest = distance;
            split = i;
        }
        if (farthest <= epsilon) return [a, b];
        var first = Approximate(points[..(split + 1)], epsilon);
        var second = Approximate(points[split..], epsilon);
        return [.. first[..^1], .. second];
    }

    public void Dispose()
    {
        _recognizer.Dispose();
        _classifier.Dispose();
        _detector.Dispose();
    }
}
