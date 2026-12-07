using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashTrans.Core;
using FlashTrans.Interop;
using FlashTrans.Services;
using FlashTrans.Views;

namespace FlashTrans.SelfTest;

/// <summary>
/// 录制动图。
///
/// GIF 那条是自己拼字节流的（每帧单独编，再把调色板和 LZW 码流接起来），
/// 这种代码「编出来的文件能不能播」光看断言看不出来，所以这里编完之后
/// 一律解回来验：帧数对不对、每帧的画面有没有错位、延时和循环标记在不在。
/// 帧序错乱和延时丢失是这类拼接最容易犯的两个错，各有一项专门盯着。
/// </summary>
static class RecordProbe
{
    public static void RunAll(Action<string, Action> step)
    {
        step("录制：帧延时按帧率换算", DelayMathProbe);
        step("录制：60 fps 的 GIF 用交错延时保持平均帧率", GifHighFpsDelayProbe);
        step("录制：小区域 60 fps 能持续采样", HighFpsCaptureProbe);
        step("录制：1080p 静止帧复用文件，保持采样和三格式时长", RepeatedCaptureProbe);
        step("录制：真实抓屏复用静止快照，变化后旧帧不被改写", CaptureReuseProbe);
        step("录制：三种格式都能编码 60 fps", HighFpsEncodeProbe);
        step("录制：实测帧率按帧间隔算", EffectiveFpsProbe);
        step("录制：动图 GIF 能解回来，帧数和尺寸都对", GifRoundTripProbe);
        step("录制：每帧画面对得上，没有错位或重复", GifFrameOrderProbe);
        step("录制：GIF 合并连续静止帧并保持停留时长", RepeatedFramesProbe);
        step("录制：GIF 局部帧还原后逐像素一致，移动与擦除无残影", GifDeltaProbe);
        step("录制：GIF 编码并行度有 CPU 和内存上限", GifParallelismProbe);
        step("录制：WebP 只合并完全相同的连续帧并累计时长", WebpRepeatedFramesProbe);
        step("录制：GIF/WebP 编码失败不破坏旧文件、不留半成品", AnimationFailureProbe);
        step("录制：写了循环标记，不会只播一遍", GifLoopProbe);
        step("录制：每帧都带延时，且等于设定帧率", GifDelayProbe);
        step("录制：不是 GIF 的字节不会被当成帧解析", GifJunkProbe);
        step("录制：真抓一段屏幕，帧数和实测帧率合理", RealRecordProbe);
        step("录制：真编动图 WebP，容器里 VP8X/ANIM/ANMF 都对", WebpRealProbe);
        step("录制：没有 img2webp 时老实退回 GIF", WebpFallbackProbe);
        step("录制：同一真实画面的三种格式体积对照", SizeCompareProbe);
        step("录制：帧率和时长的夹取范围", ClampProbe);
        step("录制：浮条能构造，进度和编码提示都会更新", HudProbe);
        step("录制：浮条优先上置、拖动避让选区、跨屏与缩放边界", HudPlacementProbe);
        step("录制：浮条真实点击、拖动和置顶不抢焦点", HudInteractionProbe);
        step("录制：工具条多了「录制」还塞得进常见屏宽", ToolbarWidthProbe);
        step("录制：Esc 要松开过一次才算停，不会开录就被判停", EscArmProbe);
        step("录制：暂停期间不抓帧，恢复后接着录", PauseProbe);
        step("录制：暂停掉的时间不算进时长，回放是连着的", PauseClockProbe);
        step("录制：暂停挂太久自己收摊", PauseTooLongProbe);
        step("录制：跟不上帧率也按秒数收，不会超时长", TimeCapProbe);
        step("录制：选区宽高吸到 4 的倍数（H.264 要求）", Snap4Probe);
        step("录制：暂停键要「刚按下」才翻转，按住不会来回切", PauseChordProbe);
        step("录制：取消键也只认「刚按下」，且编码阶段照样能按", CancelChordProbe);
        step("录制：编码阶段按取消能触发中断事件", CancelWhileEncodingProbe);
        step("录制：取消之后 Esc 和点浮条都翻不回「保存」", CancelWinsProbe);
        step("录制：取消会立刻收摊，帧不交付、临时目录删干净", CancelDiscardProbe);
        step("录制：编码中途取消，不留半成品文件", CancelEncodeProbe);
        step("录制：真实 WebP 编码进程可取消且退出后清理半成品", CancelWebpProcessProbe);
        step("录制：真编 MP4，容器和时长都对", Mp4RealProbe);
        step("录制：MP4 从 WPF 界面线程也能编", Mp4UiProbe);
        step("录制：MP4 失败不留下空文件或额外 WebP", Mp4FailureCleanupProbe);
        step("录制：MP4 中途取消保留旧文件并清理旁路", Mp4CancellationProbe);
        step("录制：无效音频退回纯视频且不残留混流文件", Mp4AudioFallbackProbe);
        step("录制：MP4 码率和边长对齐的算法", Mp4MathProbe);
        step("录制：1366×766 这种非 4 倍数尺寸也能编 MP4", Mp4OddSizeProbe);
        step("录制：MP4 旁路文件的后缀还是 .mp4", Mp4SidecarProbe);
        step("录制：MP4 画面方向没反（不是上下颠倒的）", Mp4OrientationProbe);
        step("录制：三种格式的画面方向一致", OrientationAllFormatsProbe);
        step("录制：翻行是原地对调，翻两次回到原样", FlipRowsProbe);
    }

    static void Need(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    delegate Task<AnimResult> BenchmarkSave(IReadOnlyList<string> frames, string path, int fps, RecordFormat format);

    public static void Benchmark()
    {
        var versions = new List<(string Name, BenchmarkSave Save)>
        {
            ("optimized", (frames, path, fps, format) => AnimEncoder.SaveAsync(frames, path, fps, format)),
        };
        System.Runtime.Loader.AssemblyLoadContext? baseline = null;
        try
        {
            var args = Environment.GetCommandLineArgs();
            var index = Array.IndexOf(args, "--baseline-assembly");
            if (index >= 0 && index + 1 < args.Length)
            {
                baseline = new System.Runtime.Loader.AssemblyLoadContext("record-baseline", isCollectible: true);
                var assembly = baseline.LoadFromAssemblyPath(Path.GetFullPath(args[index + 1]));
                var method = assembly.GetType("FlashTrans.Services.AnimEncoder")!.GetMethod("SaveAsync")!;
                var formatType = assembly.GetType("FlashTrans.Core.RecordFormat")!;
                versions.Insert(0, ("baseline", async (frames, path, fps, format) =>
                {
                    var task = (Task)method.Invoke(null,
                        [frames, path, fps, Enum.Parse(formatType, format.ToString()), null, CancellationToken.None])!;
                    await task.ConfigureAwait(false);
                    var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
                    return new AnimResult((string)result.GetType().GetProperty("Path")!.GetValue(result)!, format,
                        (long)result.GetType().GetProperty("Bytes")!.GetValue(result)!);
                }));
            }

            var (warmDir, warmFrames) = WriteFrames(2);
            try
            {
                foreach (var version in versions)
                    foreach (var format in new[] { RecordFormat.Gif, RecordFormat.Webp, RecordFormat.Mp4 })
                    {
                        if (format == RecordFormat.Webp && !AnimEncoder.WebpAvailable) continue;
                        if (format == RecordFormat.Mp4 && !Mp4Encoder.Available) continue;
                        Task.Run(() => version.Save(warmFrames, Path.Combine(warmDir, "warm-" + version.Name), 12, format))
                            .GetAwaiter().GetResult();
                    }
            }
            finally { Wipe(warmDir); }

            foreach (var moving in new[] { false, true })
            {
                var (dir, paths) = WriteDetailedFrames(24, 1024, 576, moving);
                try
                {
                    foreach (var format in new[] { RecordFormat.Gif, RecordFormat.Webp, RecordFormat.Mp4 })
                    {
                        if (format == RecordFormat.Webp && !AnimEncoder.WebpAvailable) continue;
                        if (format == RecordFormat.Mp4 && !Mp4Encoder.Available) continue;
                        var milliseconds = versions.ToDictionary(v => v.Name, _ => new List<double>());
                        var outputs = new Dictionary<string, AnimResult>();
                        for (var trial = 0; trial < 3; trial++)
                            foreach (var version in trial % 2 == 0 ? versions.AsEnumerable() : versions.AsEnumerable().Reverse())
                            {
                                var timer = System.Diagnostics.Stopwatch.StartNew();
                                var result = Task.Run(() => version.Save(paths,
                                    Path.Combine(dir, $"{version.Name}-{format}-{trial}"), 12, format)).GetAwaiter().GetResult();
                                milliseconds[version.Name].Add(timer.Elapsed.TotalMilliseconds);
                                outputs[version.Name] = result;
                                Need(BenchmarkFrame(result).PixelWidth == 1024, "基准编码改变了原始分辨率");
                                if (format == RecordFormat.Gif)
                                {
                                    var (delays, images) = WalkGif(File.ReadAllBytes(result.Path));
                                    Need(images > 0 && images <= paths.Count && delays.Sum() == 200, "基准 GIF 改变播放时长");
                                }
                                if (format == RecordFormat.Mp4)
                                    Need(Math.Abs(WalkMp4(File.ReadAllBytes(result.Path)).Seconds - 2) < 0.1, "MP4 基准播放时长改变");
                            }
                        if (format == RecordFormat.Gif && outputs.TryGetValue("baseline", out var original))
                        {
                            var before = GifCanvases(original.Path);
                            var after = GifCanvases(outputs["optimized"].Path);
                            var originalIndex = 0;
                            var originalEnd = before[0].Delay;
                            var time = 0;
                            foreach (var frame in after)
                            {
                                while (time >= originalEnd) originalEnd += before[++originalIndex].Delay;
                                Need(Psnr(before[originalIndex].Bitmap, frame.Bitmap) is null, "GIF 合成画面与原编码不一致");
                                time += frame.Delay;
                            }
                        }
                        foreach (var version in versions)
                            Console.WriteLine("BENCH " + System.Text.Json.JsonSerializer.Serialize(new
                            {
                                Version = version.Name, Scenario = moving ? "moving-ui" : "static-ui", Format = format.ToString(),
                                Width = 1024, Height = 576, Frames = paths.Count, Fps = 12,
                                MedianMs = Math.Round(milliseconds[version.Name].Order().ElementAt(1), 1), Bytes = outputs[version.Name].Bytes,
                                FirstFramePsnrDb = Psnr(FlipCheck.Load(paths[0]), BenchmarkFrame(outputs[version.Name])),
                            }));
                    }
                }
                finally { Wipe(dir); }
            }
        }
        finally { baseline?.Unload(); }
    }

    static BitmapSource BenchmarkFrame(AnimResult result) => result.Format == RecordFormat.Mp4
        ? Task.Run(() => FlipCheck.FirstMp4FrameAsync(result.Path)).GetAwaiter().GetResult()
        : FlipCheck.Load(result.Path);

    static double? Psnr(BitmapSource source, BitmapSource decoded)
    {
        Need(source.PixelWidth == decoded.PixelWidth && source.PixelHeight == decoded.PixelHeight, "质量比较尺寸不一致");
        var stride = source.PixelWidth * 4;
        var before = new byte[stride * source.PixelHeight];
        var after = new byte[before.Length];
        new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0).CopyPixels(before, stride, 0);
        new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0).CopyPixels(after, stride, 0);
        double error = 0;
        for (var i = 0; i < before.Length; i++)
            if ((i & 3) != 3) error += (before[i] - after[i]) * (before[i] - after[i]);
        return error == 0 ? null : Math.Round(10 * Math.Log10(255.0 * 255 * (before.Length / 4 * 3) / error), 2);
    }

    static (string Dir, List<string> Paths) WriteDetailedFrames(int count, int width, int height, bool moving)
    {
        var dir = Path.Combine(Path.GetTempPath(), "FlashTrans.recprobe." + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var paths = new List<string>();
            for (var frame = 0; frame < count; frame++)
            {
                var path = Path.Combine(dir, $"detail{frame:D5}.png");
                if (!moving && frame > 0) File.Copy(paths[0], path);
                else
                {
                    var visual = new DrawingVisual();
                    using (var drawing = visual.RenderOpen())
                    {
                        drawing.DrawRectangle(Brushes.WhiteSmoke, null, new System.Windows.Rect(0, 0, width, height));
                        drawing.DrawRectangle(Brushes.SteelBlue, null, new System.Windows.Rect(0, 0, width, 44));
                        for (var row = 0; row < height / 24; row++)
                        {
                            var label = new FormattedText(
                                $"FlashTrans  {row + (moving ? frame : 0):D4}  // pixel-perfect screen recording, ABC abc 0123456789",
                                System.Globalization.CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                                new Typeface("Consolas"), 14, Brushes.Black, 1);
                            drawing.DrawText(label, new System.Windows.Point(16, 50 + row * 24));
                        }
                        if (moving)
                            drawing.DrawRectangle(Brushes.OrangeRed, null,
                                new System.Windows.Rect(width - 100, 60 + frame * 9 % Math.Max(1, height - 100), 64, 24));
                    }
                    var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(visual);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var output = File.Create(path);
                    encoder.Save(output);
                }
                paths.Add(path);
            }
            return (dir, paths);
        }
        catch { Wipe(dir); throw; }
    }

    // ------------------------------------------------------------- 造帧

    const int W = 48;
    const int H = 32;

    /// <summary>几个差得很开的纯色。错位一帧就能立刻看出来。</summary>
    static readonly (byte B, byte G, byte R)[] Colors =
        [(0x30, 0x30, 0xE0), (0x30, 0xC0, 0x30), (0xE0, 0x60, 0x20), (0xF0, 0xF0, 0xF0)];

    static CapturedImage Solid(int i)
    {
        var (b, g, r) = Colors[i % Colors.Length];
        var buf = new byte[W * 4 * H];
        for (var p = 0; p < buf.Length; p += 4)
        {
            buf[p] = b;
            buf[p + 1] = g;
            buf[p + 2] = r;
            buf[p + 3] = 0xFF;
        }
        return new CapturedImage(W, H, buf);
    }

    /// <summary>写 n 帧 PNG 到一个临时目录，返回目录和帧路径。用完记得 Wipe。</summary>
    static (string Dir, List<string> Paths) WriteFrames(int n)
    {
        var dir = Path.Combine(Path.GetTempPath(), "FlashTrans.recprobe." + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var paths = new List<string>();
        for (var i = 0; i < n; i++)
        {
            var p = Path.Combine(dir, $"f{i:D5}.png");
            Solid(i).SavePng(p);
            paths.Add(p);
        }
        return (dir, paths);
    }

    static void Wipe(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* 临时文件，删不掉就算了 */ }
    }

    /// <summary>取一帧正中间那个像素的颜色。纯色帧，取哪个点都一样。</summary>
    static (byte B, byte G, byte R) Center(BitmapSource f)
    {
        var c = new FormatConvertedBitmap(f, PixelFormats.Bgra32, null, 0);
        var px = new byte[4];
        c.CopyPixels(new System.Windows.Int32Rect(f.PixelWidth / 2, f.PixelHeight / 2, 1, 1), px, 4, 0);
        return (px[0], px[1], px[2]);
    }

    static BitmapFrame[] DecodeGif(string path)
    {
        using var fs = File.OpenRead(path);
        var dec = new GifBitmapDecoder(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return dec.Frames.ToArray();
    }

    static List<(BitmapSource Bitmap, int Delay)> GifCanvases(string path)
    {
        var frames = DecodeGif(path);
        var delays = WalkGif(File.ReadAllBytes(path)).Delays;
        var width = frames[0].PixelWidth;
        var height = frames[0].PixelHeight;
        var canvas = new byte[width * height * 4];
        var result = new List<(BitmapSource, int)>();
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            var metadata = (BitmapMetadata)frame.Metadata;
            var left = Convert.ToInt32(metadata.GetQuery("/imgdesc/Left"));
            var top = Convert.ToInt32(metadata.GetQuery("/imgdesc/Top"));
            var disposal = Convert.ToInt32(metadata.GetQuery("/grctlext/Disposal"));
            Need(disposal == 1, "变化区域未使用保留画布的处置方式");
            var stride = frame.PixelWidth * 4;
            var pixels = new byte[stride * frame.PixelHeight];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, stride, 0);
            for (var row = 0; row < frame.PixelHeight; row++)
            {
                var srcRow = row * stride;
                var dstRow = ((top + row) * width + left) * 4;
                for (var col = 0; col < stride; col += 4)
                {
                    // GIF 增量帧将未变化像素设为透明（alpha == 0），保留画布上的上一帧像素。
                    if (pixels[srcRow + col + 3] == 0) continue;
                    canvas[dstRow + col] = pixels[srcRow + col];
                    canvas[dstRow + col + 1] = pixels[srcRow + col + 1];
                    canvas[dstRow + col + 2] = pixels[srcRow + col + 2];
                    canvas[dstRow + col + 3] = pixels[srcRow + col + 3];
                }
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, canvas, width * 4);
            bitmap.Freeze();
            result.Add((bitmap, delays[i]));
        }
        return result;
    }

    // ------------------------------------------------------------- 数学

    static void DelayMathProbe()
    {
        Need(AnimEncoder.DelayCentis(10) == 10, "10 fps 应该是 10 厘秒一帧");
        Need(AnimEncoder.DelayMillis(10) == 100, "10 fps 应该是 100 毫秒一帧");
        Need(AnimEncoder.DelayCentis(30) == 3, "30 fps 约 3 厘秒一帧");
        Need(AnimEncoder.DelayMillis(30) == 33, "30 fps 约 33 毫秒一帧");
        // 固定延时辅助方法仍保留 2 厘秒下限；真正编 GIF 时会用累计时间交错 1/2，
        // 才能在格式允许的范围内逼近 60 fps。
        Need(AnimEncoder.DelayCentis(200) == 2, "帧率再高，GIF 延时也不能低于 2 厘秒");
        Need(AnimEncoder.DelayMillis(500) == 10, "WebP 延时不能低于 10 毫秒");
        Need(AnimEncoder.DelayMillis(60) == 17, "60 fps 的 WebP 延时应约为 17 毫秒");
    }

    static void GifHighFpsDelayProbe()
    {
        var delays = Enumerable.Range(0, 60)
            .Select(i => AnimEncoder.GifDelayCentis(60, i))
            .ToArray();
        Need(delays.All(d => d is 1 or 2), "60 fps GIF 延时只能在 1/2 厘秒之间交错");
        Need(delays.Contains(1) && delays.Contains(2), "60 fps GIF 没有交错延时");
        Need(delays.Sum() == 100, "60 帧 GIF 一秒的累计延时不对");
    }

    static void HighFpsCaptureProbe()
    {
        var result = Task.Run(() => RecordService.RunAsync(
                SmallRegion(), fps: 60, maxSeconds: 2, capture: FakeCapture))
            .GetAwaiter().GetResult();
        try
        {
            Need(result.Stopped != RecordStop.Failed, "60 fps 录制失败");
            Need(result.Paths.Count >= 80 && result.Paths.Count <= 120,
                $"60 fps 小区域帧数不合理：{result.Paths.Count}");
            Need(result.EffectiveFps >= 35,
                $"60 fps 小区域实测过低：{result.EffectiveFps:0.#}");
            Need(result.Paths.All(File.Exists), "高帧率录制有临时帧缺失");
        }
        finally { result.Cleanup(); }
    }

    static void RepeatedCaptureProbe()
    {
        const int width = 1920, height = 1080;
        var images = new CapturedImage[3];
        for (var frame = 0; frame < images.Length; frame++)
        {
            var pixels = new byte[width * height * 4];
            for (var p = 0; p < pixels.Length; p += 4)
            {
                pixels[p] = 40;
                pixels[p + 1] = (byte)(80 + frame * 40);
                pixels[p + 2] = 160;
                pixels[p + 3] = 255;
            }
            images[frame] = new CapturedImage(width, height, pixels);
        }
        var calls = 0;
        var result = Task.Run(() => RecordService.RunAsync(new RECT { Right = width, Bottom = height }, 60, 2,
            capture: _ => images[Math.Min(2, calls++ / 40)])).GetAwaiter().GetResult();
        try
        {
            Need(result.Stopped == RecordStop.Limit && result.Paths.Count == calls && calls > 40,
                "复用帧文件丢失采样或提前结束");
            var unique = result.Paths.Distinct().ToArray();
            Need(unique.Length == (calls - 1) / 40 + 1 && Directory.GetFiles(result.Dir, "*.png").Length == unique.Length,
                "连续相同画面仍重复写入 PNG，或不同画面被错误合并");
            for (var i = 0; i < result.Paths.Count; i++)
                Need(result.Paths[i] == unique[i / 40], "复用文件打乱采样顺序");
            var fps = Math.Max(1, (int)Math.Round(result.EffectiveFps));
            var seconds = result.Paths.Count / (double)fps;
            foreach (var format in new[] { RecordFormat.Gif, RecordFormat.Webp, RecordFormat.Mp4 })
            {
                if (format == RecordFormat.Webp && !AnimEncoder.WebpAvailable) continue;
                if (format == RecordFormat.Mp4 && !Mp4Encoder.Available) continue;
                var encoded = Task.Run(() => AnimEncoder.SaveAsync(result.Paths, Path.Combine(result.Dir, "repeat"), fps, format))
                    .GetAwaiter().GetResult();
                var duration = format switch
                {
                    RecordFormat.Gif => WalkGif(File.ReadAllBytes(encoded.Path)).Delays.Sum() / 100d,
                    RecordFormat.Webp => WalkWebp(File.ReadAllBytes(encoded.Path)).Durations.Sum() / 1000d,
                    _ => WalkMp4(File.ReadAllBytes(encoded.Path)).Seconds,
                };
                Need(Math.Abs(duration - seconds) < 0.02, $"复用采集帧后 {format} 播放时长不正确：{duration:0.000}/{seconds:0.000}");
            }
            var actualBytes = unique.Sum(p => new FileInfo(p).Length);
            var repeatedBytes = result.Paths.Sum(p => new FileInfo(p).Length);
            Console.WriteLine($"       合成 1080p 采样：{calls} 帧，{result.EffectiveFps:0.0} fps，{unique.Length} 个 PNG，"
                + $"临时帧 {actualBytes / 1024d:0} KB（逐帧保存需 {repeatedBytes / 1024d:0} KB）");
        }
        finally { result.Cleanup(); }
    }

    static void CaptureReuseProbe()
    {
        var surface = new System.Windows.Controls.Border { Background = Brushes.SteelBlue };
        var window = new System.Windows.Window
        {
            Left = 100, Top = 100, Width = 640, Height = 400, WindowStyle = System.Windows.WindowStyle.None,
            ResizeMode = System.Windows.ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false,
            Topmost = true, Content = surface,
        };
        try
        {
            window.Show(); window.UpdateLayout();
            var until = Environment.TickCount64 + 100;
            while (Environment.TickCount64 < until) { Pump(); Thread.Sleep(10); }
            var firstPoint = surface.PointToScreen(new System.Windows.Point(8, 8));
            var lastPoint = surface.PointToScreen(new System.Windows.Point(surface.ActualWidth - 8, surface.ActualHeight - 8));
            using var session = ScreenCaptureSession.Open((int)firstPoint.X, (int)firstPoint.Y,
                (int)(lastPoint.X - firstPoint.X), (int)(lastPoint.Y - firstPoint.Y))
                ?? throw new InvalidOperationException("无法初始化真实抓屏");
            var original = session.Grab() ?? throw new InvalidOperationException("首帧抓屏失败");
            Need(ReferenceEquals(original, session.Grab(original)), "静止画面没有复用像素快照");
            var saved = original.Pixels.ToArray();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10; i++) Need(session.Grab() is not null, "普通抓屏失败");
            var baselineBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10; i++) Need(ReferenceEquals(original, session.Grab(original)), "静止抓屏未保持复用");
            var reusedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Need(reusedBytes < baselineBytes / 10, "静止抓屏仍分配大量托管内存");
            surface.Background = Brushes.OrangeRed;
            CapturedImage? changed = original;
            until = Environment.TickCount64 + 3000;
            while (ReferenceEquals(changed, original) && Environment.TickCount64 < until)
            {
                window.UpdateLayout(); Pump(); Thread.Sleep(10);
                changed = session.Grab(original);
            }
            Need(changed is not null && !ReferenceEquals(changed, original), "真实画面改变后仍返回旧快照");
            Need(original.Pixels.AsSpan().SequenceEqual(saved), "新抓屏修改了仍在编码的旧帧");
            Need(changed!.Pixels[2] > changed.Pixels[0] && original.Pixels[2] < original.Pixels[0], "颜色变化没有正确捕获");
            Console.WriteLine($"       真实 {original.Width}×{original.Height} 静止抓屏 10 次，托管分配 "
                + $"{baselineBytes / 1024d:0} KB → {reusedBytes / 1024d:0.0} KB");
        }
        finally { window.Close(); Pump(); }
    }

    static void HighFpsEncodeProbe()
    {
        var (dir, paths) = WriteFrames(60);
        try
        {
            var gif = AnimEncoder.SaveAsync(
                    paths, Path.Combine(dir, "high-gif"), 60, RecordFormat.Gif)
                .GetAwaiter().GetResult();
            var (delays, images) = WalkGif(File.ReadAllBytes(gif.Path));
            Need(images == 60 && delays.Count == 60, "60 fps GIF 帧数或延时块不完整");
            Need(delays.Sum() == 100, "60 fps GIF 一秒累计延时不对");

            if (AnimEncoder.WebpAvailable)
            {
                var webp = AnimEncoder.SaveAsync(
                        paths, Path.Combine(dir, "high-webp"), 60, RecordFormat.Webp)
                    .GetAwaiter().GetResult();
                Need(webp.Format == RecordFormat.Webp && webp.Bytes > 0,
                    "60 fps WebP 编码失败");
            }

            if (Mp4Encoder.Available)
            {
                var mp4 = AnimEncoder.SaveAsync(
                        paths, Path.Combine(dir, "high-mp4"), 60, RecordFormat.Mp4)
                    .GetAwaiter().GetResult();
                var (boxes, seconds) = WalkMp4(File.ReadAllBytes(mp4.Path));
                Need(mp4.Format == RecordFormat.Mp4 && boxes.Contains("moov") && boxes.Contains("mdat"),
                    "60 fps MP4 容器不完整");
                Need(seconds is >= 0.5 and <= 1.5,
                    $"60 fps MP4 时长不对：{seconds:0.00}s");
            }
        }
        finally { Wipe(dir); }
    }

    static void EffectiveFpsProbe()
    {
        // 11 帧铺在 1 秒里 = 10 个间隔 = 10 fps
        Need(Math.Abs(RecordService.Effective(11, 0, 1000, 10) - 10) < 0.01,
            "11 帧 / 1 秒应该算出 10 fps");
        // 目标 10 fps 但实际只抓到 5 帧、跨了 2 秒 —— 必须算出 2，
        // 拿目标值 10 去写延时的话，出来的动图是 5 倍快放
        Need(Math.Abs(RecordService.Effective(5, 0, 2000, 10) - 2) < 0.01,
            "跟不上目标帧率时要算出实测值");
        Need(RecordService.Effective(1, 0, 0, 10) == 10, "只有一帧时用目标帧率");
        Need(RecordService.Effective(2, 100, 100, 10) == 10, "帧间隔为 0 时用目标帧率");
    }

    static void ClampProbe()
    {
        Need(RecordService.MaxFps == 60, "录制帧率上限应为 60 fps");
        Need(RecordService.ClampFps(0) == RecordService.MinFps, "帧率下限");
        Need(RecordService.ClampFps(999) == RecordService.MaxFps, "帧率上限");
        Need(RecordService.ClampSeconds(0) == RecordService.MinSeconds, "时长下限");
        Need(RecordService.ClampSeconds(99999) == RecordService.MaxSeconds, "时长上限");
    }

    /// <summary>
    /// 拆帧那步碰到不认识的字节要老实返回 null。
    /// 它是按 GIF 的块结构一路往下走的，越界或者猜错块类型就会读出垃圾长度，
    /// 拿那个长度去切数组就是异常。
    /// </summary>
    static void GifJunkProbe()
    {
        Need(AnimEncoder.SplitSingleGif([]) is null, "空字节不该被当成 GIF");
        Need(AnimEncoder.SplitSingleGif([0x89, (byte)'P', (byte)'N', (byte)'G']) is null,
            "PNG 头不该被当成 GIF");
        // 有正确的 GIF 头，但后面被截断了
        Need(AnimEncoder.SplitSingleGif("GIF89a"u8.ToArray()) is null, "截断的 GIF 不该解出帧");

        var (dir, paths) = WriteFrames(1);
        try
        {
            // 一个真文件的字节，但它是 PNG——录制链路上传错文件就是这个样子
            var real = File.ReadAllBytes(paths[0]);
            Need(AnimEncoder.SplitSingleGif(real) is null, "PNG 文件的字节不该解出 GIF 帧");
        }
        finally { Wipe(dir); }
    }

    // ------------------------------------------------------------- GIF

    static void GifRoundTripProbe()
    {
        var (dir, paths) = WriteFrames(5);
        try
        {
            var gif = Path.Combine(dir, "out.gif");
            AnimEncoder.BuildGif(paths, gif, fps: 10);

            Need(new FileInfo(gif).Length > 0, "编出来是个空文件");
            var frames = DecodeGif(gif);
            Need(frames.Length == 5, $"应该有 5 帧，解出来 {frames.Length} 帧");
            Need(frames[0].PixelWidth == W && frames[0].PixelHeight == H,
                $"尺寸不对：{frames[0].PixelWidth}×{frames[0].PixelHeight}");
        }
        finally { Wipe(dir); }
    }

    /// <summary>
    /// 每帧一个差得很开的纯色，解回来逐帧比。
    /// 拼字节流最容易犯的错就是把某一帧的调色板配到另一帧的码流上，
    /// 那样帧数还是对的，但画面全错——只数帧数查不出来。
    /// </summary>
    static void GifFrameOrderProbe()
    {
        var (dir, paths) = WriteFrames(4);
        try
        {
            var gif = Path.Combine(dir, "out.gif");
            AnimEncoder.BuildGif(paths, gif, fps: 10);

            var frames = DecodeGif(gif);
            Need(frames.Length == 4, $"应该有 4 帧，解出来 {frames.Length} 帧");
            for (var i = 0; i < 4; i++)
            {
                var got = Center(frames[i]);
                var want = Colors[i];
                // 容差 8：GIF 是 256 色，量化可能挪一两个色阶
                Need(Math.Abs(got.B - want.B) <= 8
                     && Math.Abs(got.G - want.G) <= 8
                     && Math.Abs(got.R - want.R) <= 8,
                    $"第 {i} 帧颜色不对：要 {want}，得到 {got}");
            }
        }
        finally { Wipe(dir); }
    }

    static void GifLoopProbe()
    {
        var (dir, paths) = WriteFrames(3);
        try
        {
            var gif = Path.Combine(dir, "out.gif");
            AnimEncoder.BuildGif(paths, gif, fps: 10);
            var bytes = File.ReadAllBytes(gif);

            // 没有 NETSCAPE2.0 这个扩展块，GIF 只播一遍就停在最后一帧
            var tag = "NETSCAPE2.0"u8;
            var found = false;
            for (var i = 0; i + tag.Length <= bytes.Length && !found; i++)
                found = bytes.AsSpan(i, tag.Length).SequenceEqual(tag);
            Need(found, "没写 NETSCAPE2.0，动图只会播一遍");
        }
        finally { Wipe(dir); }
    }

    static void RepeatedFramesProbe()
    {
        var (dir, source) = WriteFrames(3);
        try
        {
            var order = new[] { 0, 0, 0, 1, 1, 2, 0, 0, 2, 2, 2, 1 };
            var paths = order.Select(i => source[i]).ToArray();
            var result = Task.Run(() => AnimEncoder.SaveAsync(paths, Path.Combine(dir, "repeated"), 12, RecordFormat.Gif))
                .GetAwaiter().GetResult();
            var frames = DecodeGif(result.Path);
            var (delays, count) = WalkGif(File.ReadAllBytes(result.Path));
            var grouped = new[] { 0, 1, 2, 0, 2, 1 };
            Need(frames.Length == grouped.Length && count == grouped.Length
                && delays.SequenceEqual(new[] { 25, 17, 8, 17, 25, 8 }), "重复 GIF 帧未合并或停留时间改变");
            for (var i = 0; i < grouped.Length; i++)
            {
                var color = Center(frames[i]);
                var expected = Colors[grouped[i]];
                Need(Math.Abs(color.R - expected.R) <= 8 && Math.Abs(color.G - expected.G) <= 8 && Math.Abs(color.B - expected.B) <= 8,
                    $"并行编码后第 {i} 帧画面顺序错误");
            }

            AnimEncoder.BuildGif(Enumerable.Repeat(source[0], 1311).ToArray(), Path.Combine(dir, "long.gif"), 2);
            var longDelays = WalkGif(File.ReadAllBytes(Path.Combine(dir, "long.gif"))).Delays;
            Need(longDelays.SequenceEqual(new[] { 65535, 15 }), "超长静止画面延时溢出");
        }
        finally { Wipe(dir); }
    }

    static void GifDeltaProbe()
    {
        var (dir, _) = WriteFrames(0);
        try
        {
            const int width = 320, height = 180;
            var paths = new List<string>();
            var references = new List<BitmapSource>();
            for (var frame = 0; frame < 6; frame++)
            {
                var pixels = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                    for (var x = 0; x < width; x++)
                    {
                        var p = (y * width + x) * 4;
                        var value = (byte)(40 + (x / 10 + y / 10) % 8 * 24);
                        pixels[p] = pixels[p + 1] = pixels[p + 2] = value;
                        pixels[p + 3] = 255;
                        if (frame < 5 && x >= frame * 61 && x < frame * 61 + 20 && y >= 60 && y < 80)
                        { pixels[p] = 20; pixels[p + 1] = 50; pixels[p + 2] = 230; }
                    }
                var path = Path.Combine(dir, $"move{frame}.png");
                new CapturedImage(width, height, pixels).SavePng(path);
                paths.Add(path);
                var reference = Path.Combine(dir, $"single{frame}.gif");
                AnimEncoder.BuildGif([path], reference, 10);
                references.Add(FlipCheck.Load(reference));
            }
            var output = Path.Combine(dir, "delta.gif");
            AnimEncoder.BuildGif(paths, output, 10);
            var decoded = GifCanvases(output);
            Need(decoded.Count == paths.Count, "变化帧被合并");
            for (var i = 0; i < decoded.Count; i++)
                Need(decoded[i].Delay == 10 && Psnr(references[i], decoded[i].Bitmap) is null,
                    $"第 {i} 帧的局部画面、调色板或擦除位置不正确");
            Need(DecodeGif(output).Skip(1).All(f => f.PixelHeight < height), "局部变化仍被编码为整幅图像");
            Need(new FileInfo(output).Length < Directory.GetFiles(dir, "single*.gif").Sum(p => new FileInfo(p).Length) * 0.6,
                "局部变化没有有效减少 GIF 体积");
        }
        finally { Wipe(dir); }
    }

    static void GifParallelismProbe()
    {
        foreach (var (width, height) in new[] { (64, 48), (1024, 576), (1920, 1080), (3840, 2160), (7680, 4320) })
        {
            var parallelism = AnimEncoder.GifEncodingParallelism(width, height);
            Need(parallelism is >= 1 and <= 4 && parallelism <= Math.Max(1, Environment.ProcessorCount / 2), "GIF 编码并行度超过 CPU 上限");
            Need(parallelism == 1 || (long)width * height * 16 * parallelism <= 96L * 1024 * 1024, "大帧编码超过并行内存预算");
        }
    }

    static void WebpRepeatedFramesProbe()
    {
        var (dir, source) = WriteFrames(2);
        try
        {
            var paths = new[] { source[0], source[0], source[0], source[1], source[1], source[0] };
            var grouped = AnimEncoder.WebpFrames(paths, 10);
            Need(grouped.Count == 3 && grouped.Select(f => f.DurationMs).SequenceEqual(new[] { 300, 200, 100 }), "WebP 连续重复帧的停留时长错误");
            Need(grouped.Select(f => f.Path).SequenceEqual(new[] { source[0], source[1], source[0] }), "WebP 错误合并了不连续的相同画面");
            Need(AnimEncoder.WebpFrames(Enumerable.Range(0, 60).Select(i => source[i % 2]).ToArray(), 60)
                .Sum(f => f.DurationMs) == 1000, "60 fps WebP 的一秒累计延时不正确");
            if (!AnimEncoder.WebpAvailable) return;
            var result = Task.Run(() => AnimEncoder.SaveAsync(paths, Path.Combine(dir, "grouped"), 10, RecordFormat.Webp))
                .GetAwaiter().GetResult();
            var (animation, loop, durations) = WalkWebp(File.ReadAllBytes(result.Path));
            Need(animation && loop == 0 && durations.SequenceEqual(new[] { 300, 200, 100 }), "实际 WebP 容器丢失了累计帧时长");
        }
        finally { Wipe(dir); }
    }

    static void AnimationFailureProbe()
    {
        var (dir, paths) = WriteFrames(2);
        try
        {
            var missing = Path.Combine(dir, "missing.png");
            var corrupt = Path.Combine(dir, "corrupt.png");
            File.WriteAllText(corrupt, "not a bitmap");
            foreach (var format in new[] { RecordFormat.Gif, RecordFormat.Webp })
            {
                if (format == RecordFormat.Webp && !AnimEncoder.WebpAvailable) continue;
                var outputDir = Path.Combine(dir, format.ToString());
                Directory.CreateDirectory(outputDir);
                var target = Path.Combine(outputDir, "existing." + format.ToString().ToLowerInvariant());
                var original = new byte[] { 1, 2, 3, 4 };
                File.WriteAllBytes(target, original);
                foreach (var invalid in new[] { missing, corrupt })
                {
                    var failed = false;
                    try
                    {
                        Task.Run(() => AnimEncoder.SaveAsync([.. paths, invalid], Path.Combine(outputDir, "existing"), 10, format))
                            .GetAwaiter().GetResult();
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or FileFormatException or NotSupportedException or InvalidOperationException)
                    {
                        failed = true;
                    }
                    Need(failed, "无效输入帧却没有报告失败");
                    Need(File.ReadAllBytes(target).AsSpan().SequenceEqual(original), "失败编码覆盖了原有目标文件");
                    Need(Directory.GetFiles(outputDir).Length == 1, "失败编码留下了半成品");
                }
            }
        }
        finally { Wipe(dir); }
    }

    static void CancelWebpProcessProbe()
    {
        if (!AnimEncoder.WebpAvailable) return;
        var (dir, paths) = WriteDetailedFrames(60, 768, 432, moving: true);
        using var cancel = new CancellationTokenSource();
        Task<AnimResult>? pending = null;
        try
        {
            var output = Path.Combine(dir, "output");
            Directory.CreateDirectory(output);
            var before = EncoderProcesses();
            pending = Task.Run(() => AnimEncoder.SaveAsync(paths, Path.Combine(output, "cancelled"), 30,
                RecordFormat.Webp, ct: cancel.Token));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var children = new HashSet<int>();
            while (!pending.IsCompleted && DateTime.UtcNow < deadline)
            {
                children = EncoderProcesses(); children.ExceptWith(before);
                if (children.Count > 0) break;
                Thread.Sleep(5);
            }
            Need(children.Count > 0 && !pending.IsCompleted, "未观察到实际运行中的 WebP 编码进程");
            cancel.Cancel();
            var cancelled = false;
            try { pending.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { cancelled = true; }
            Need(cancelled, "WebP 编码没有传播用户取消");
            Need(Directory.GetFiles(output).Length == 0, "WebP 取消后仍留有半成品");
            Need(!EncoderProcesses().Overlaps(children), "WebP 取消完成后编码进程仍在运行");
        }
        finally
        {
            cancel.Cancel();
            try { pending?.GetAwaiter().GetResult(); } catch { }
            Wipe(dir);
        }
    }

    static HashSet<int> EncoderProcesses()
    {
        var ids = new HashSet<int>();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("img2webp"))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, AnimEncoder.FindImg2Webp(), StringComparison.OrdinalIgnoreCase))
                        ids.Add(process.Id);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return ids;
    }

    /// <summary>
    /// 每帧的延时。WPF 的 GifBitmapDecoder 读不到帧延时（它的元数据里没这一项），
    /// 所以这里自己按块结构走一遍，把图形控制扩展里的延时挑出来。
    /// 不用「在整个文件里搜那几个字节」：LZW 码流里出现同样的字节是随时可能的，
    /// 那样搜出来的数目对不上，还查不出为什么。
    /// </summary>
    static void GifDelayProbe()
    {
        var (dir, paths) = WriteFrames(3);
        try
        {
            var gif = Path.Combine(dir, "out.gif");
            AnimEncoder.BuildGif(paths, gif, fps: 5);   // 5 fps = 20 厘秒
            var (delays, images) = WalkGif(File.ReadAllBytes(gif));

            Need(images == 3, $"应该有 3 个图像块，走到 {images} 个");
            Need(delays.Count == 3, $"每帧都该有延时，只找到 {delays.Count} 个");
            foreach (var d in delays)
                Need(d == 20, $"5 fps 该是 20 厘秒，得到 {d}");
        }
        finally { Wipe(dir); }
    }

    /// <summary>按 GIF 的块结构走一遍，返回所有帧延时和图像块个数。</summary>
    static (List<int> Delays, int Images) WalkGif(byte[] g)
    {
        var delays = new List<int>();
        var images = 0;

        var packed = g[10];
        var p = 13;
        if ((packed & 0x80) != 0) p += 3 * (1 << ((packed & 0x07) + 1));

        while (p < g.Length && g[p] != 0x3B)
        {
            if (g[p] == 0x21)                       // 扩展块
            {
                var label = g[p + 1];
                if (label == 0xF9) delays.Add(g[p + 4] | (g[p + 5] << 8));
                p += 2;
                p = SkipSubBlocks(g, p);
            }
            else if (g[p] == 0x2C)                  // 图像块
            {
                images++;
                var ip = g[p + 9];
                p += 10;
                if ((ip & 0x80) != 0) p += 3 * (1 << ((ip & 0x07) + 1));
                p++;                                // LZW 最小码长
                p = SkipSubBlocks(g, p);
            }
            else break;                             // 不认识，别猜
        }
        return (delays, images);
    }

    static int SkipSubBlocks(byte[] g, int p)
    {
        while (p < g.Length)
        {
            var len = g[p];
            p++;
            if (len == 0) break;
            p += len;
        }
        return Math.Min(p, g.Length);
    }

    // ------------------------------------------------------------- 工具条

    /// <summary>
    /// 「录制」是工具条上第 N 个按钮，每加一个它就更宽。
    /// PlaceToolbar 会把它夹回画布内，所以不会掉出屏幕，但夹到贴边之后
    /// 它就不再跟着选区右沿走了——选区在屏幕左边时工具条却飘在右边，很难找。
    /// 1366 是还在用的最窄的常见笔记本宽度，超过它就该考虑折行或者收进菜单了。
    ///
    /// 顺便验一下「录制」这个按钮真的在条上：光量宽度的话，
    /// 按钮压根没加上去也一样能过。
    /// </summary>
    static void ToolbarWidthProbe()
    {
        var bar = CaptureOverlay.ToolbarForShot();
        bar.Measure(new System.Windows.Size(
            double.PositiveInfinity, double.PositiveInfinity));
        var w = bar.DesiredSize.Width;

        Need(w > 0, "工具条量出来是 0 宽");
        Need(w <= 1366, $"工具条 {w:F0} DIP，比 1366 还宽，窄屏上摆不下");

        var texts = AllText(bar);
        Need(texts.Contains("录制"), $"工具条上没有「录制」按钮：{texts}");
        Need(texts.Contains("长截图"), "顺手确认原有按钮还在");
    }

    // ------------------------------------------------------------- 浮条

    /// <summary>
    /// 录制浮条。它带 Ellipse、定时器和 WS_EX_* 那套，这些只有真显示出来才走得到
    /// （SourceInitialized 和 Loaded 都得真有窗口句柄）。
    ///
    /// 这一项会在屏幕上闪一下浮条——它自己要贴到选区旁边，摆不到 -4000 去。
    /// </summary>
    static void HudProbe()
    {
        try
        {
            foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
            {
                ThemeService.ApplyTheme(theme);
                var region = new RECT { Left = 100, Top = 180, Right = 800, Bottom = 600 };
                var hud = new RecordHud(region, maxSeconds: 300, captureAudio: true);
                try
                {
                    hud.Show(); hud.UpdateLayout(); Pump();
                    Need(!hud.Stopped, "刚建出来不该是已停止");
                    SaveHud(hud, $"record-{theme}-empty.png");
                    hud.Report(5, TimeSpan.FromSeconds(1.5)); hud.UpdateLayout();
                    var t = AllText(hud);
                    Need(t.Contains("5 帧") && t.Contains("1.5"), $"进度内容不正确：{t}");
                    SaveHud(hud, $"record-{theme}-recording.png");
                    foreach (var width in new[] { 360d, 768d })
                    {
                        hud.SizeToContent = System.Windows.SizeToContent.Height;
                        hud.Width = width;
                        foreach (var state in new[] { "long", "paused", "english" })
                        {
                            hud.Report(18000, TimeSpan.FromSeconds(299.9));
                            if (state == "paused") hud.TogglePause();
                            if (state == "english")
                                Descendants<System.Windows.Controls.TextBlock>(hud).Single(b => b.Name == "RecordStatus")
                                    .Text = "Recording a long window title — ABC abc 0123456789 / 300 seconds";
                            hud.UpdateLayout(); Pump();
                            foreach (var control in Descendants<System.Windows.FrameworkElement>(hud)
                                .Where(e => e.Name.StartsWith("Record", StringComparison.Ordinal) && e.IsVisible))
                            {
                                var bounds = control.TransformToAncestor(hud).TransformBounds(new System.Windows.Rect(control.RenderSize));
                                Need(bounds.Left >= 0 && bounds.Right <= hud.ActualWidth + 0.5 && bounds.Bottom <= hud.ActualHeight + 0.5,
                                    $"{theme} / {width} / {state} 下控件溢出：{control.Name}");
                            }
                            SaveHud(hud, $"record-{theme}-{width}-{state}.png");
                        }
                    }
                    hud.ReportEncoding(18000); hud.UpdateLayout();
                    Need(AllText(hud).Contains("编码"), "编码阶段没有改提示");
                    Need(!Descendants<System.Windows.Controls.Border>(hud).Single(b => b.Name == "RecordMute").IsVisible,
                        "编码阶段仍有无效静音按钮");
                    SaveHud(hud, $"record-{theme}-encoding.png");
                }
                finally { hud.Close(); Pump(); }
            }
        }
        finally { ThemeService.ApplyTheme(AppTheme.Dark); }
    }

    static void SaveHud(System.Windows.Window window, string name)
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "--preview-dir");
        if (index < 0 || index + 1 >= args.Length) return;
        Directory.CreateDirectory(args[index + 1]);
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(args[index + 1], name));
        encoder.Save(output);
    }

    static void HudPlacementProbe()
    {
        foreach (var scale in new[] { 1d, 1.25, 1.5, 2d })
        {
            var monitor = new System.Windows.Rect(-1920 / scale, 0, 1920 / scale, 1080 / scale);
            var selection = new System.Windows.Rect(monitor.Left + 100 / scale, 180 / scale, 1200 / scale, 600 / scale);
            var point = RecordHud.Position(selection, monitor, 500, 48);
            Need(point.Y + 48 <= selection.Top, "有上方空间时工具栏仍放到底部");
            foreach (var desired in new[] { new System.Windows.Point(-9999, -9999), selection.TopLeft,
                selection.BottomRight, new System.Windows.Point(9999, 9999) })
            {
                var moved = RecordHud.Position(selection, monitor, 500, 48, desired);
                var box = new System.Windows.Rect(moved.X, moved.Y, 500, 48);
                var overlap = System.Windows.Rect.Intersect(box, selection);
                Need(monitor.Contains(box) && (overlap.IsEmpty || overlap.Width * overlap.Height == 0),
                    "拖动后超出显示器或侵入可避让的录制区域");
            }
            var full = RecordHud.Position(monitor, monitor, 500, 48);
            Need(full.Y == monitor.Top && monitor.Contains(new System.Windows.Rect(full.X, full.Y, 500, 48)),
                "满屏录制的工具栏未留在顶部可见位置");
        }
    }

    static void HudInteractionProbe()
    {
        var foreground = Win32.GetForegroundWindow();
        Win32.GetCursorPos(out var cursor);
        var target = new System.Windows.Window
        {
            Title = "录制工具栏交互自测", Left = 240, Top = 260, Width = 480, Height = 260,
            ShowInTaskbar = false, Topmost = true, Content = new System.Windows.Controls.TextBox { Text = "录制目标 / Recording target" },
        };
        RecordHud? hud = null;
        System.Windows.Window? cover = null;
        try
        {
            target.Show(); target.UpdateLayout(); Pump();
            var targetHandle = new System.Windows.Interop.WindowInteropHelper(target).Handle;
            Click((System.Windows.FrameworkElement)target.Content, targetHandle);
            WaitFor(() => Win32.GetForegroundWindow() == targetHandle, "测试目标未取得前台焦点");
            Need(Win32.GetWindowRect(targetHandle, out var region), "无法读取录制测试区域");
            hud = new RecordHud(region, 30, captureAudio: true);
            hud.Show(); hud.UpdateLayout(); Pump();
            var handle = new System.Windows.Interop.WindowInteropHelper(hud).Handle;
            var pause = Descendants<System.Windows.Controls.Border>(hud).Single(b => b.Name == "RecordPause");
            Click(pause, handle);
            Need(hud.Paused && !hud.Stopped && Win32.GetForegroundWindow() == targetHandle,
                "暂停按钮未生效、误停止或抢走目标焦点");
            Click(pause, handle);
            Need(!hud.Paused, "继续按钮未恢复录制");
            var grip = Descendants<System.Windows.Controls.Primitives.Thumb>(hud).Single();
            var from = grip.PointToScreen(new System.Windows.Point(grip.ActualWidth / 2, grip.ActualHeight / 2));
            var originalLeft = hud.Left;
            Win32.SetCursorPos((int)from.X, (int)from.Y);
            SendMouse(0x0002);
            WaitFor(() => grip.IsDragging, "拖动手柄未捕获鼠标");
            Win32.SetCursorPos((int)from.X + 80, (int)from.Y - 20);
            WaitFor(() => Math.Abs(hud.Left - originalLeft) > 20, "工具栏拖动未移动");
            SendMouse(0x0004);
            WaitFor(() => !grip.IsDragging, "拖动结束未释放鼠标");
            var movedLeft = hud.Left;
            hud.TogglePause(); hud.Report(18000, TimeSpan.FromSeconds(29.9)); hud.UpdateLayout(); Pump();
            Need(Math.Abs(hud.Left - movedLeft) < 1 && !hud.Stopped && Win32.GetForegroundWindow() == targetHandle,
                "更新进度后工具栏跳回原位、拖动误停止或抢焦点");

            cover = new System.Windows.Window
            {
                WindowStyle = System.Windows.WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
                Topmost = true, Left = hud.Left, Top = hud.Top, Width = hud.ActualWidth, Height = hud.ActualHeight,
                Content = new System.Windows.Controls.Border { Background = Brushes.White },
            };
            cover.Show(); cover.UpdateLayout(); Pump();
            var buttonPoint = pause.PointToScreen(new System.Windows.Point(pause.ActualWidth / 2, pause.ActualHeight / 2));
            WaitFor(() => Win32.GetAncestor(Win32.WindowFromPoint(new POINT { X = (int)buttonPoint.X, Y = (int)buttonPoint.Y }),
                Win32.GA_ROOT) == handle, "新置顶窗口出现后工具栏仍被遮住");
            Need(Win32.GetForegroundWindow() == targetHandle, "恢复置顶抢走目标焦点");
            SaveHud(hud, "record-dragged.png");
            cover.Close(); cover = null;
            var stop = Descendants<System.Windows.Controls.Border>(hud).Single(b => b.Name == "RecordStop");
            Click(stop, handle);
            Need(hud.Stopped && !hud.Cancelled && !hud.Paused, "停止并保存按钮状态不正确");
            Need(AllText(hud).Contains("正在停止"), "停止之后没有及时更新反馈");
        }
        finally
        {
            SendMouse(0x0004);
            cover?.Close(); hud?.Close(); target.Close(); Pump();
            Win32.SetCursorPos(cursor.X, cursor.Y);
            if (foreground != IntPtr.Zero) Win32.SetForegroundWindow(foreground);
        }

        static void WaitFor(Func<bool> done, string message)
        {
            var until = Environment.TickCount64 + 3000;
            while (!done() && Environment.TickCount64 < until) { Pump(); Thread.Sleep(10); }
            Need(done(), message);
        }
        static void SendMouse(uint flags)
        {
            INPUT[] inputs = [new INPUT { type = Win32.INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags } } }];
            Need(Win32.SendInput(1, inputs, System.Runtime.InteropServices.Marshal.SizeOf<INPUT>()) == 1, "无法发送测试鼠标输入");
        }
        static void Click(System.Windows.FrameworkElement element, IntPtr expectedWindow)
        {
            System.Windows.Window.GetWindow(element).UpdateLayout();
            Pump();
            var point = element.PointToScreen(new System.Windows.Point(element.ActualWidth / 2, element.ActualHeight / 2));
            var position = new POINT { X = (int)point.X, Y = (int)point.Y };
            WaitFor(() => Win32.GetAncestor(Win32.WindowFromPoint(position), Win32.GA_ROOT) == expectedWindow,
                "测试控件被遮挡，停止发送点击");
            var released = false;
            System.Windows.Input.MouseButtonEventHandler handler = (_, _) => released = true;
            element.PreviewMouseLeftButtonUp += handler;
            try
            {
                Win32.SetCursorPos(position.X, position.Y); SendMouse(0x0002); SendMouse(0x0004);
                WaitFor(() => released, $"测试点击未送达控件 {element.Name}，位置 {point}");
                Pump();
            }
            finally { element.PreviewMouseLeftButtonUp -= handler; }
        }
    }

    /// <summary>
    /// 「Esc 按着的时候点了录制」这个情况。以前的写法会在头 60ms 内就判定用户要停，
    /// 录出来 0 帧，提示只说「录制没成功」，看不出真正原因。
    ///
    /// 不 Show 也不 Pump：那样定时器不会真的跑起来，喂进去的值就是唯一的输入源，
    /// 不会被机器上此刻 Esc 的真实状态搅进来。
    /// </summary>
    static void EscArmProbe()
    {
        var hud = new RecordHud(new RECT { Left = 0, Top = 0, Right = 100, Bottom = 100 }, 30, captureAudio: false);
        try
        {
            Need(!hud.Stopped, "刚建出来不该是已停止");

            // 一上来就按着 Esc：连着几拍都不该判停
            for (var i = 0; i < 5; i++) hud.WatchEsc(escDown: true);
            Need(!hud.Stopped, "Esc 一直按着（还没松过）不该被判成用户要停");

            hud.WatchEsc(escDown: false);      // 松开了，从这儿起才算
            Need(!hud.Stopped, "松开 Esc 本身不是「停」");

            hud.WatchEsc(escDown: true);
            Need(hud.Stopped, "松开之后再按 Esc 应该停");
        }
        finally { hud.Close(); }
    }

    static string AllText(System.Windows.DependencyObject root)
        => string.Join(" ", Descendants<System.Windows.Controls.TextBlock>(root).Select(t => t.Text));

    static IEnumerable<T> Descendants<T>(System.Windows.DependencyObject root)
        where T : System.Windows.DependencyObject
    {
        if (root is T hit) yield return hit;
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
            foreach (var d in Descendants<T>(VisualTreeHelper.GetChild(root, i)))
                yield return d;
    }

    static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    // ------------------------------------------------------------- 真抓屏

    /// <summary>
    /// 真去抓一小块屏幕录 1 秒，然后把录到的帧编成 GIF 再解回来。
    /// 前面那些用造的帧测拼接逻辑，这一项测的是整条链子接没接上：
    /// 抓屏 → 落 PNG → 编码 → 能解开。
    ///
    /// 跑在线程池上（Task.Run 包一层）：这个进程建过 Application，当前线程上装着
    /// DispatcherSynchronizationContext，而自测这会儿没有在跑消息循环。直接
    /// GetResult 的话，RunAsync 里 await 之后的续体会被 Post 回这个不转的 Dispatcher，
    /// 于是双方互等，整个自测挂死。
    /// </summary>
    static void RealRecordProbe()
    {
        var screen = ScreenCapture.VirtualScreen();
        var region = new RECT
        {
            Left = screen.Left + 8,
            Top = screen.Top + 8,
            Right = screen.Left + 8 + 64,
            Bottom = screen.Top + 8 + 48,
        };

        var rec = Task.Run(() => RecordService.RunAsync(region, fps: 4, maxSeconds: 2))
                      .GetAwaiter().GetResult();
        try
        {
            Need(rec.Stopped != RecordStop.Failed, "一帧都没抓到");
            // 4 fps × 2 秒 = 8 帧是上限；机器慢的时候会少抓几帧，但不该少于 3
            Need(rec.Paths.Count is >= 3 and <= 8,
                $"帧数不合理：{rec.Paths.Count}（4 fps 录 2 秒）");
            Need(rec.Paths.All(File.Exists), "有帧文件不在");
            Need(rec.EffectiveFps is >= 1 and <= RecordService.MaxFps,
                $"实测帧率不合理：{rec.EffectiveFps}");

            var gif = Path.Combine(rec.Dir, "real.gif");
            AnimEncoder.BuildGif(rec.Paths, gif, (int)Math.Round(rec.EffectiveFps));
            var frames = DecodeGif(gif);
            Need(frames.Length >= 1 && frames.Length <= rec.Paths.Count, "真实录制未保留有效画面");
            Need(WalkGif(File.ReadAllBytes(gif)).Delays.Sum() == Enumerable.Range(0, rec.Paths.Count)
                .Sum(i => AnimEncoder.GifDelayCentis((int)Math.Round(rec.EffectiveFps), i)), "真实录制合并后时长改变");
            Need(frames[0].PixelWidth == 64 && frames[0].PixelHeight == 48,
                $"尺寸不对：{frames[0].PixelWidth}×{frames[0].PixelHeight}");
        }
        finally
        {
            rec.Cleanup();
        }
        Need(!Directory.Exists(rec.Dir), "临时目录没被清掉");
    }

    // ------------------------------------------------------------- WebP

    /// <summary>
    /// 真编一张动图 WebP，然后按 RIFF 容器结构验它是不是「动」的。
    ///
    /// 只验「文件生成了、能打开」不够——一张静态 WebP 也能过那种断言。
    /// 动图 WebP 的标志是 VP8X 里的 animation 位、一个 ANIM 块（带循环次数）
    /// 和每帧一个 ANMF 块（带这一帧的毫秒延时），逐个查出来才算数。
    ///
    /// img2webp.exe 不在时跳过：它不是编译产物，机器上可能压根没放。
    /// </summary>
    static void WebpRealProbe()
    {
        if (!AnimEncoder.WebpAvailable) return;

        var (dir, paths) = WriteFrames(4);
        try
        {
            var res = Task.Run(() => AnimEncoder.SaveAsync(
                    paths, Path.Combine(dir, "out"), fps: 10, RecordFormat.Webp))
                .GetAwaiter().GetResult();

            Need(!res.FellBack, "有 img2webp 却退回了 GIF");
            Need(res.Format == RecordFormat.Webp, $"格式不是 WebP：{res.Format}");
            Need(res.Path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase),
                $"后缀不对：{res.Path}");
            Need(res.Bytes > 0 && res.Bytes == new FileInfo(res.Path).Length,
                "报告的大小跟文件实际大小不一致");

            var (animBit, loop, durations) = WalkWebp(File.ReadAllBytes(res.Path));
            Need(animBit, "VP8X 里没置 animation 位，这是张静态 WebP");
            Need(loop == 0, $"循环次数该是 0（无限），得到 {loop}");
            Need(durations.Count == 4, $"该有 4 个 ANMF 帧，得到 {durations.Count}");
            foreach (var d in durations)
                Need(d == 100, $"10 fps 该是 100 毫秒一帧，得到 {d}");
        }
        finally { Wipe(dir); }
    }

    /// <summary>
    /// 走一遍 WebP 的 RIFF 容器，挑出动图相关的那三样：
    /// VP8X 的 animation 位、ANIM 的循环次数、每个 ANMF 的帧延时。
    /// </summary>
    static (bool AnimBit, int Loop, List<int> Durations) WalkWebp(byte[] d)
    {
        Need(d.Length > 12, "WebP 文件太短");
        Need(d[0] == 'R' && d[1] == 'I' && d[2] == 'F' && d[3] == 'F', "不是 RIFF");
        Need(d[8] == 'W' && d[9] == 'E' && d[10] == 'B' && d[11] == 'P', "不是 WEBP");

        var animBit = false;
        var loop = -1;
        var durations = new List<int>();

        var p = 12;
        while (p + 8 <= d.Length)
        {
            var cc = System.Text.Encoding.ASCII.GetString(d, p, 4);
            var size = BitConverter.ToInt32(d, p + 4);
            if (size < 0 || p + 8 + size > d.Length) break;
            var body = p + 8;

            switch (cc)
            {
                // VP8X 的第一个字节是标志位，bit1 = animation
                case "VP8X" when size >= 1:
                    animBit = (d[body] & 0x02) != 0;
                    break;
                // ANIM：4 字节背景色 + 2 字节循环次数
                case "ANIM" when size >= 6:
                    loop = d[body + 4] | (d[body + 5] << 8);
                    break;
                // ANMF：帧头 16 字节，第 12..14 是 24 位小端的毫秒延时
                case "ANMF" when size >= 16:
                    durations.Add(d[body + 12] | (d[body + 13] << 8) | (d[body + 14] << 16));
                    break;
            }
            p = body + size + (size & 1);   // 块要按偶数字节对齐
        }
        return (animBit, loop, durations);
    }

    /// <summary>
    /// 把 img2webp 挪走，确认这时候选 WebP 会老实退回 GIF 而不是报错。
    /// 用户拿绿色版只拷了个 exe 走就是这个情况，不该让人白录一遍。
    /// 挪走的文件在 finally 里放回去。
    /// </summary>
    static void WebpFallbackProbe()
    {
        var tool = AnimEncoder.FindImg2Webp();
        if (tool is null) return;                 // 本来就没有，这项没意义
        var aside = tool + ".probe-aside";

        var (dir, paths) = WriteFrames(2);
        try
        {
            File.Move(tool, aside);
            Need(!AnimEncoder.WebpAvailable, "挪走之后还认为 WebP 可用");

            var res = Task.Run(() => AnimEncoder.SaveAsync(
                    paths, Path.Combine(dir, "fb"), fps: 10, RecordFormat.Webp))
                .GetAwaiter().GetResult();

            Need(res.FellBack, "没有 img2webp 时该标记「退回了 GIF」");
            Need(res.Format == RecordFormat.Gif, $"该退回 GIF，得到 {res.Format}");
            Need(res.Path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase),
                $"后缀该是 .gif：{res.Path}");
            Need(DecodeGif(res.Path).Length == 2, "退回的 GIF 帧数不对");
        }
        finally
        {
            if (File.Exists(aside)) File.Move(aside, tool, overwrite: true);
            Wipe(dir);
        }
        Need(AnimEncoder.WebpAvailable, "探针没把 img2webp 放回去");
    }

    /// <summary>
    /// 拿真实屏幕内容两种格式各编一遍比大小。
    ///
    /// 这一项不光是断言，也是把数字打出来看——「WebP 比 GIF 小」这话得有个量级。
    /// 用真实屏幕而不是造的纯色帧：纯色帧 LZW 能压到几百字节，两边都小得没意义，
    /// 比出来的比例跟实际录屏差得远。
    /// </summary>
    static void SizeCompareProbe()
    {
        if (!AnimEncoder.WebpAvailable) return;

        var screen = ScreenCapture.VirtualScreen();
        var region = new RECT
        {
            Left = screen.Left + 8,
            Top = screen.Top + 8,
            Right = Math.Min(screen.Right, screen.Left + 8 + 640),
            Bottom = Math.Min(screen.Bottom, screen.Top + 8 + 480),
        };

        var rec = Task.Run(() => RecordService.RunAsync(region, fps: 5, maxSeconds: 2))
                      .GetAwaiter().GetResult();
        try
        {
            Need(rec.Paths.Count >= 3, $"抓到的帧太少：{rec.Paths.Count}");
            var fps = Math.Max(1, (int)Math.Round(rec.EffectiveFps));

            var webp = Task.Run(() => AnimEncoder.SaveAsync(
                    rec.Paths, Path.Combine(rec.Dir, "cmp"), fps, RecordFormat.Webp))
                .GetAwaiter().GetResult();
            var gif = Task.Run(() => AnimEncoder.SaveAsync(
                    rec.Paths, Path.Combine(rec.Dir, "cmp"), fps, RecordFormat.Gif))
                .GetAwaiter().GetResult();

            var line = $"       {rec.Paths.Count} 帧 "
                + $"{region.Right - region.Left}×{region.Bottom - region.Top}："
                + $"GIF {gif.Bytes / 1024.0:0} KB → WebP {webp.Bytes / 1024.0:0} KB"
                + $"（小 {gif.Bytes / (double)webp.Bytes:0.#} 倍）";

            if (Mp4Encoder.Available)
            {
                var mp4 = Task.Run(() => AnimEncoder.SaveAsync(
                        rec.Paths, Path.Combine(rec.Dir, "cmp"), fps, RecordFormat.Mp4))
                    .GetAwaiter().GetResult();
                if (mp4.Format == RecordFormat.Mp4)
                {
                    line += $" → MP4 {mp4.Bytes / 1024.0:0} KB"
                        + $"（小 {gif.Bytes / (double)mp4.Bytes:0.#} 倍）";
                    Need(mp4.Bytes > 0, "MP4 编码输出为空");
                }
            }
            Console.WriteLine(line);

            // 静止 GIF 已可缩成一帧，格式大小顺序由内容决定，不能再固定要求 MP4 最小。
            Need(webp.Format == RecordFormat.Webp && webp.Bytes > 0 && gif.Bytes > 0, "动图编码失败或输出为空");
        }
        finally { rec.Cleanup(); }
    }

    // ------------------------------------------------------------- 暂停

    /// <summary>屏幕左上角一小块，够快就行。</summary>
    static RECT SmallRegion(int w = 64, int h = 48)
    {
        var s = ScreenCapture.VirtualScreen();
        return new RECT
        {
            Left = s.Left + 8, Top = s.Top + 8,
            Right = s.Left + 8 + w, Bottom = s.Top + 8 + h,
        };
    }

    static CapturedImage FakeCapture(RECT region)
    {
        var width = Math.Max(2, region.Right - region.Left);
        var height = Math.Max(2, region.Bottom - region.Top);
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x40;
            pixels[i + 1] = 0x80;
            pixels[i + 2] = 0xC0;
            pixels[i + 3] = 0xFF;
        }
        return new CapturedImage(width, height, pixels);
    }

    /// <summary>
    /// 暂停期间一帧都不该抓，恢复之后还能接着抓。
    ///
    /// 直接数帧：先让它录一会儿，按下暂停，记住那一刻的帧数，等半秒再看还是不是
    /// 这个数——涨了就说明暂停没拦住抓帧，出来的动图里会多一段静止画面。
    /// </summary>
    static void PauseProbe()
    {
        var paused = false;
        var frames = 0;
        var rec = Task.Run(async () =>
        {
            var run = RecordService.RunAsync(SmallRegion(), fps: 10, maxSeconds: 10,
                onProgress: (n, _) => frames = n,
                paused: () => Volatile.Read(ref paused),
                capture: FakeCapture);

            // 录够几帧再按暂停
            while (Volatile.Read(ref frames) < 3) await Task.Delay(20);

            Volatile.Write(ref paused, true);
            await Task.Delay(150);                       // 让它把手上那一帧走完
            var atPause = Volatile.Read(ref frames);
            await Task.Delay(500);                       // 暂停期间：这半秒不该有新帧
            var afterHold = Volatile.Read(ref frames);

            Volatile.Write(ref paused, false);
            await Task.Delay(400);                       // 恢复之后该继续涨
            var afterResume = Volatile.Read(ref frames);

            return (await run, atPause, afterHold, afterResume);
        }).GetAwaiter().GetResult();

        var (r, atPause, afterHold, afterResume) = rec;
        try
        {
            Need(afterHold == atPause,
                $"暂停期间还在抓帧：{atPause} → {afterHold}");
            Need(afterResume > afterHold,
                $"恢复之后没接着录：{afterHold} → {afterResume}");
            Need(r.Pauses == 1, $"该记录 1 次暂停，得到 {r.Pauses}");
            Need(r.PausedFor.TotalMilliseconds >= 400,
                $"暂停时长记少了：{r.PausedFor.TotalMilliseconds:0} 毫秒");
            Need(r.Paths.Count == frames && r.Paths.Distinct().Count() == 1,
                "暂停前后的静止画面没有复用文件，或丢失采样记录");
            Need(r.Paths.All(File.Exists), "有帧文件不在");
        }
        finally { r.Cleanup(); }
    }

    /// <summary>
    /// 暂停掉的时间不进 Elapsed，也不吃时长预算。
    ///
    /// 这是「回放连续」的根据：Elapsed 是拿来算实测帧率、再换成每帧延时的。
    /// 要是把暂停的 5 秒算进去，帧率会被算低好几倍，出来的动图慢得像卡住。
    /// </summary>
    static void PauseClockProbe()
    {
        var paused = false;
        var (r, endedDuringPause) = Task.Run(async () =>
        {
            var run = RecordService.RunAsync(SmallRegion(), fps: 10, maxSeconds: 2,
                paused: () => Volatile.Read(ref paused),
                capture: FakeCapture);
            await Task.Delay(300);
            Volatile.Write(ref paused, true);
            await Task.Delay(2300);
            var ended = run.IsCompleted;
            Volatile.Write(ref paused, false);
            return (await run, ended);
        }).GetAwaiter().GetResult();

        try
        {
            Need(!endedDuringPause, "暂停期间墙上时间超过录制预算，录制提前结束了");
            // 暂停超过整个录制预算，恢复后仍须录够剩余的活动时间。
            Need(r.Elapsed.TotalSeconds <= 2.5,
                $"暂停的时间被算进 Elapsed 了：{r.Elapsed.TotalSeconds:0.0}s（预算 2s）");
            Need(r.PausedFor.TotalMilliseconds >= 2200,
                $"暂停时长记少了：{r.PausedFor.TotalMilliseconds:0} 毫秒");
            Need(r.Paths.Count >= 8,
                $"暂停吃掉了时长预算，只录到 {r.Paths.Count} 帧（2 秒 10 fps）");
            Need(r.EffectiveFps >= 4,
                $"实测帧率被暂停拖低了：{r.EffectiveFps:0.#}");
        }
        finally { r.Cleanup(); }
    }

    /// <summary>
    /// 按了暂停就走开：到闸就自己收，已经录到的帧照样交出来。
    /// 用 maxPausedMs 把 10 分钟那道闸调到 300 毫秒，不然这一项得跑十分钟。
    /// </summary>
    static void PauseTooLongProbe()
    {
        var frames = 0;
        var r = Task.Run(async () =>
        {
            var run = RecordService.RunAsync(SmallRegion(), fps: 10, maxSeconds: 60,
                onProgress: (n, _) => frames = n,
                paused: () => Volatile.Read(ref frames) >= 2,   // 录到 2 帧就一直暂停着
                maxPausedMs: 300,
                capture: FakeCapture);
            return await run;
        }).GetAwaiter().GetResult();

        try
        {
            Need(r.Stopped == RecordStop.PausedTooLong,
                $"该因为暂停太久收摊，得到 {r.Stopped}");
            Need(r.Paths.Count >= 2, $"已经录到的帧该交出来，得到 {r.Paths.Count}");
            Need(r.Paths.All(File.Exists), "有帧文件不在");
            Need(r.PausedFor.TotalMilliseconds >= 250,
                $"暂停时长没记上：{r.PausedFor.TotalMilliseconds:0} 毫秒");
        }
        finally { r.Cleanup(); }
    }

    /// <summary>
    /// 时长上限是按秒算的，不是「录满 fps × 秒数 帧就收」。
    ///
    /// 要 60 fps 而机器只跟得上十几帧的时候，光数帧的话「最长 2 秒」会变成
    /// 录满 120 帧、实际拖很久。这里要一块大区域 + 高帧率去逼出「跟不上」，
    /// 然后验墙上时间没超出上限太多。
    /// </summary>
    static void TimeCapProbe()
    {
        // 用整个虚拟屏 + 高帧率覆盖「编码跟不上」的情况；优化后也允许刚好录满
        // 帧数上限，关键是墙上时间不能越过时长预算太多。
        var s = ScreenCapture.VirtualScreen();
        var r = Task.Run(() => RecordService.RunAsync(s, fps: 60, maxSeconds: 2))
                    .GetAwaiter().GetResult();
        try
        {
            Need(r.Stopped != RecordStop.Failed, "一帧都没抓到");
            var full = 60 * 2;
            Need(r.Paths.Count <= full, $"帧数超过上限：{r.Paths.Count} > {full}");
            Need(r.Elapsed.TotalSeconds <= 2.8,
                $"超了时长上限：{r.Elapsed.TotalSeconds:0.00}s（上限 2s，"
                + $"抓到 {r.Paths.Count} 帧 / 上限 {full} 帧）");
            Console.WriteLine($"       全屏 {s.Right - s.Left}×{s.Bottom - s.Top} 要 {full} 帧，"
                              + $"实际 {r.Paths.Count} 帧 {r.Elapsed.TotalSeconds:0.00}s，"
                              + $"实测 {r.EffectiveFps:0.#} fps");
        }
        finally { r.Cleanup(); }
    }

    /// <summary>
    /// 宽高吸到 4 的倍数，左上角不动。
    /// 系统 H.264 编码器差 2 就抛 0x80004005，不是只要偶数就行。
    /// </summary>
    static void Snap4Probe()
    {
        var odd = new RECT { Left = 11, Top = 7, Right = 11 + 101, Bottom = 7 + 55 };
        var s = RecordService.Snap4(odd);
        Need(s.Left == 11 && s.Top == 7, $"左上角动了：{s.Left},{s.Top}");
        Need(s.Right - s.Left == 100, $"宽该吸到 100，得到 {s.Right - s.Left}");
        Need(s.Bottom - s.Top == 52, $"高该吸到 52，得到 {s.Bottom - s.Top}");

        var even = new RECT { Left = 0, Top = 0, Right = 64, Bottom = 48 };
        var t = RecordService.Snap4(even);
        Need(t.Right - t.Left == 64 && t.Bottom - t.Top == 48, "本来是 4 的倍数的被改了");

        // 1366×768 是用户那台的屏幕宽度：偶数，但不是 4 的倍数。
        // 这一格就是「选了 MP4 直接报错」的原样，别再放它过去。
        var screen = new RECT { Left = 0, Top = 0, Right = 1366, Bottom = 768 };
        var f = RecordService.Snap4(screen);
        Need(f.Right - f.Left == 1364, $"1366 该吸到 1364，得到 {f.Right - f.Left}");
        Need(f.Bottom - f.Top == 768, $"768 本来就对，被改成了 {f.Bottom - f.Top}");
        Need((f.Right - f.Left) % 4 == 0 && (f.Bottom - f.Top) % 4 == 0, "吸完还不是 4 的倍数");

        // 空选区不该变成负数
        var empty = new RECT { Left = 5, Top = 5, Right = 5, Bottom = 5 };
        var e = RecordService.Snap4(empty);
        Need(e.Right - e.Left == 0 && e.Bottom - e.Top == 0, "空选区被算出了负宽高");
    }

    /// <summary>
    /// 暂停键的边沿判定：按住不放只翻一次。
    /// 轮询是 60 毫秒一拍，按住 200 毫秒就是三四拍，
    /// 判定写成「按着就翻」的话一次按键会来回切好几次，看起来就是「暂停键失灵」。
    /// </summary>
    static void PauseChordProbe()
    {
        var hud = new RecordHud(SmallRegion(), 30, captureAudio: false);
        try
        {
            hud.Show();
            Pump();
            Need(!hud.Paused, "刚开始就是暂停状态");

            hud.WatchPauseChord(true);     // 按下
            Need(hud.Paused, "按下没进暂停");
            hud.WatchPauseChord(true);     // 按住
            hud.WatchPauseChord(true);
            Need(hud.Paused, "按住把暂停又翻回去了");

            hud.WatchPauseChord(false);    // 松开：不该有动作
            Need(hud.Paused, "松开就取消暂停了");

            hud.WatchPauseChord(true);     // 再按一次：恢复
            Need(!hud.Paused, "再按一次没恢复");

            // 编码阶段按了不算——那时候已经没帧可录
            hud.ReportEncoding(5);
            hud.WatchPauseChord(false);
            hud.WatchPauseChord(true);
            Need(!hud.Paused, "编码阶段还能被按成暂停");
        }
        finally { hud.Close(); Pump(); }
    }

    // ------------------------------------------------------------- 取消

    /// <summary>
    /// 取消键的边沿判定。跟暂停那项一个道理，但多验一条：编码阶段必须还能按。
    /// 「只能暂停不能取消」就是从这儿来的——编几百帧要好几秒，那段时间用户最想反悔。
    /// </summary>
    static void CancelChordProbe()
    {
        var hud = new RecordHud(SmallRegion(), 30, captureAudio: false);
        try
        {
            hud.Show();
            Pump();
            Need(!hud.Cancelled, "刚建出来就是已取消");

            hud.WatchCancelChord(false);   // 没按：不该有动作
            Need(!hud.Cancelled, "没按就取消了");

            hud.WatchCancelChord(true);
            Need(hud.Cancelled, "按下没取消");

            var fired = 0;
            hud.CancelRequested += () => fired++;
            hud.WatchCancelChord(true);    // 按住：不该重复触发
            hud.WatchCancelChord(true);
            Need(fired == 0, $"按住重复触发了取消：{fired} 次");
        }
        finally { hud.Close(); Pump(); }
    }

    /// <summary>
    /// 编码阶段按取消要能触发事件——录制循环这时已经退出，只剩这个事件能去掐编码。
    /// 单开一项是因为上一项里浮条已经是「已取消」状态了，再按不会有事件。
    /// </summary>
    static void CancelWhileEncodingProbe()
    {
        var hud = new RecordHud(SmallRegion(), 30, captureAudio: false);
        try
        {
            hud.Show();
            Pump();
            var fired = 0;
            hud.CancelRequested += () => fired++;

            hud.ReportEncoding(120);
            Need(!hud.Cancelled, "报编码把浮条变成已取消了");

            hud.WatchCancelChord(true);
            Need(hud.Cancelled, "编码阶段按取消没生效");
            Need(fired == 1, $"编码阶段取消该触发一次事件，实际 {fired} 次");
        }
        finally { hud.Close(); Pump(); }
    }

    /// <summary>
    /// 取消之后再按 Esc 或者点浮条，都不能翻回「停止并保存」。
    /// 这两条路本来都是置 Stopped 的，而 Stopped 那条会去编码保存——
    /// 正好跟用户刚按的取消相反。
    /// </summary>
    static void CancelWinsProbe()
    {
        var hud = new RecordHud(SmallRegion(), 30, captureAudio: false);
        try
        {
            hud.Cancel();
            Need(hud.Cancelled, "Cancel() 没置上标志");
            Need(!hud.Stopped, "取消不该顺带置上 Stopped");

            // Esc：先松开一次让它 armed，再按下
            hud.WatchEsc(escDown: false);
            hud.WatchEsc(escDown: true);
            Need(!hud.Stopped, "取消之后按 Esc 又翻回了「停止并保存」");

            // 暂停也不该还能按
            hud.WatchPauseChord(true);
            Need(!hud.Paused, "取消之后还能按成暂停");
        }
        finally { hud.Close(); }
    }

    /// <summary>
    /// 取消要真的中断录制循环，并且录到的帧一律不交付。
    ///
    /// 验三件事：状态是 Cancelled（不是 Stopped，也不是 Failed——取消常常正好是
    /// 0 帧，报 Failed 的话用户看到的是「录制没成功」）、墙上时间远小于时长预算、
    /// 临时目录能删干净（帧文件的句柄都放开了，没有还在写盘的）。
    /// </summary>
    static void CancelDiscardProbe()
    {
        var frames = 0;
        var cancel = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = Task.Run(async () =>
        {
            var run = RecordService.RunAsync(SmallRegion(), fps: 10, maxSeconds: 30,
                onProgress: (n, _) => frames = n,
                discarded: () => Volatile.Read(ref cancel),
                capture: FakeCapture);

            while (Volatile.Read(ref frames) < 3) await Task.Delay(20);
            Volatile.Write(ref cancel, true);
            return await run;
        }).GetAwaiter().GetResult();
        sw.Stop();

        try
        {
            Need(r.Stopped == RecordStop.Cancelled,
                $"取消该报 Cancelled，得到 {r.Stopped}");
            // 预算 30 秒，取消是在录到 3 帧（约 0.3 秒）之后按的
            Need(sw.Elapsed.TotalSeconds < 5,
                $"取消没中断循环，跑了 {sw.Elapsed.TotalSeconds:0.0}s（预算 30s）");
        }
        finally { r.Cleanup(); }

        // Cleanup 之后临时目录必须没了：取消时如果还有帧在写盘，句柄没放开就删不掉，
        // 用户的临时目录里会一次次攒下几百 MB 的 PNG。
        Need(!Directory.Exists(r.Dir), $"取消之后临时目录还在：{r.Dir}");
    }

    /// <summary>
    /// 编码中途取消：不能在截图目录里留下半成品。
    ///
    /// 用 GIF 这条（自己的逐帧循环，每帧查一次 token，不依赖外部程序，也不依赖
    /// 系统有没有 H.264 编码器）。
    ///
    /// 帧列表把那 40 个文件重复堆到 800 项：磁盘上还是 40 个小文件，但编码要走
    /// 800 轮「解 PNG + 量化 + LZW」，稳稳是秒级。不这么做的话 48×32 的 40 帧
    /// 可能十几毫秒就编完了，取消根本插不进去，这一项会时绿时红。
    /// </summary>
    static void CancelEncodeProbe()
    {
        var (dir, paths) = WriteFrames(40);
        var many = Enumerable.Repeat(paths, 20).SelectMany(p => p).ToList();
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        var outNoExt = Path.Combine(outDir, "cancelled");
        try
        {
            using var cts = new CancellationTokenSource();
            var cancelled = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Task.Run(async () =>
                {
                    var enc = AnimEncoder.SaveAsync(many, outNoExt, 10, RecordFormat.Gif, null, cts.Token);
                    cts.CancelAfter(50);   // 编了一小会儿就掐
                    await enc;
                }).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { cancelled = true; }
            sw.Stop();

            Need(cancelled, "编码没有因为取消而中断");
            // 取消得跟手：每帧查一次 token，最多等一帧。给到 3 秒是给慢机器留的余量，
            // 但 800 帧真编完远不止这个数，所以这条能分辨「真中断了」和「编完才放手」。
            Need(sw.Elapsed.TotalSeconds < 3,
                $"取消之后还编了 {sw.Elapsed.TotalSeconds:0.0}s 才放手");
            // 半成品必须删掉：留个能双击打开、播到一半就断的 GIF 比什么都不留更糟
            var left = Directory.GetFiles(outDir);
            Need(left.Length == 0,
                $"取消之后还留着文件：{string.Join(", ", left.Select(Path.GetFileName))}");
        }
        finally { Wipe(dir); }
    }

    // ------------------------------------------------------------- MP4

    /// <summary>
    /// 真编一个 MP4，然后按 ISO BMFF 的盒子结构验。
    ///
    /// 跟 WebP 那项一个思路：只验「文件存在、不是 0 字节」太松——转码半路失败也可能
    /// 留下个有 ftyp 没 mdat 的残文件，播起来就是 0 秒。所以这里查四件事：
    /// ftyp 在最前、moov 和 mdat 都在、时长跟帧数对得上。
    ///
    /// 系统没有 H.264 编码器时跳过（精简版系统会这样）。
    /// </summary>
    static void Mp4RealProbe()
    {
        if (!Mp4Encoder.Available) return;

        var (dir, paths) = WriteFrames(10);
        try
        {
            var res = Task.Run(() => AnimEncoder.SaveAsync(
                    paths, Path.Combine(dir, "out"), fps: 10, RecordFormat.Mp4))
                .GetAwaiter().GetResult();

            Need(res.Format == RecordFormat.Mp4,
                $"格式不是 MP4：{res.Format}（{res.FellBackWhy}）");
            Need(!res.FellBack, $"退档了：{res.FellBackWhy}");
            Need(res.Path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase),
                $"后缀不对：{res.Path}");
            Need(res.Bytes > 0 && res.Bytes == new FileInfo(res.Path).Length,
                "报告的大小跟文件实际大小不一致");

            var (boxes, seconds) = WalkMp4(File.ReadAllBytes(res.Path));
            Need(boxes.Count > 0 && boxes[0] == "ftyp",
                $"第一个盒子该是 ftyp，得到 {(boxes.Count > 0 ? boxes[0] : "空")}");
            Need(boxes.Contains("moov"), "没有 moov 盒子，播放器读不出这是什么");
            Need(boxes.Contains("mdat"), "没有 mdat 盒子，里面一帧画面都没有");
            // 10 帧 10 fps = 1 秒。转码器对首尾帧的处理有出入，给宽一点。
            Need(seconds is >= 0.5 and <= 2.0,
                $"时长不对：{seconds:0.00} 秒（10 帧 10 fps 该是 1 秒左右）");
            Console.WriteLine($"       MP4 {res.Bytes / 1024.0:0} KB，时长 {seconds:0.00}s，"
                              + $"盒子：{string.Join(" ", boxes.Take(6))}");
        }
        finally { Wipe(dir); }
    }

    static void Mp4UiProbe()
    {
        if (!Mp4Encoder.Available) return;

        var (dir, paths) = WriteFrames(10);
        try
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var task = AnimEncoder.SaveAsync(
                paths, Path.Combine(dir, "ui-out"), fps: 10, RecordFormat.Mp4);
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.FromCurrentSynchronizationContext());
            System.Windows.Threading.Dispatcher.PushFrame(frame);

            var res = task.GetAwaiter().GetResult();
            Need(res.Format == RecordFormat.Mp4 && !res.FellBack,
                $"UI 线程转码退档：{res.Format}（{res.FellBackWhy}）");
            Need(res.Bytes > 0 && new FileInfo(res.Path).Length == res.Bytes,
                "UI 线程转码输出为空或大小不一致");
            var (boxes, seconds) = WalkMp4(File.ReadAllBytes(res.Path));
            Need(boxes.Contains("moov") && boxes.Contains("mdat"),
                "UI 线程转码缺少 MP4 数据盒子");
            Need(seconds is >= 0.5 and <= 2.0,
                $"UI 线程转码时长不对：{seconds:0.00} 秒");
        }
        finally { Wipe(dir); }
    }

    /// <summary>
    /// 边长是「偶数但不是 4 的倍数」时也得能编出来。
    ///
    /// 这是 1.7.0「录制视频直接错误」的真凶。上面那两个 MP4 探针用的是 48×32，
    /// 正好都是 4 的倍数，所以一路绿灯，而用户 1366 宽的屏幕一录就抛
    /// COMException 0x80004005：CanTranscode 那步还是 true，报错要等到真开始转码。
    /// `--mp4lab` 按边长扫出来的：636 成 638 败 640 成 642 败，宽高两边一样。
    ///
    /// 所以这里故意造 1366×766 这种尺寸，逼着 SaveAsync 自己把边长吸下去。
    /// 帧给得少一点：这个尺寸一帧就是 4MB，编太多这项会拖慢整个自测。
    /// </summary>
    static void Mp4OddSizeProbe()
    {
        if (!Mp4Encoder.Available) return;

        // 宽高都是偶数、都不是 4 的倍数；1366 就是用户那台的屏幕宽度
        var dir = Path.Combine(Path.GetTempPath(), "FlashTrans.mp4odd." + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            const int w = 1366, h = 766;
            var paths = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                var (b, g, r) = Colors[i % Colors.Length];
                var buf = new byte[w * 4 * h];
                for (var p = 0; p < buf.Length; p += 4)
                {
                    buf[p] = b; buf[p + 1] = g; buf[p + 2] = r; buf[p + 3] = 0xFF;
                }
                var f = Path.Combine(dir, $"o{i:D5}.png");
                new CapturedImage(w, h, buf).SavePng(f);
                paths.Add(f);
            }

            var res = Task.Run(() => Mp4Encoder.SaveAsync(paths, Path.Combine(dir, "odd.mp4"), 10))
                          .GetAwaiter().GetResult();
            Need(res.Bytes > 0, "1366×766 编出来是 0 字节");
            var (boxes, _) = WalkMp4(File.ReadAllBytes(res.Path));
            Need(boxes.Contains("moov") && boxes.Contains("mdat"),
                "1366×766 编出来缺 MP4 数据盒子");
        }
        finally { Wipe(dir); }
    }

    /// <summary>
    /// 旁路文件跟最终文件不同名，后缀还是 .mp4。
    ///
    /// 后缀这条是防御性的：Media Foundation 挑写出器时参考扩展名。
    /// （1.7.0 那版「MP4 一选就报错」的真因不在这儿，是边长不是 4 的倍数，
    /// 见 Mp4MathProbe 和 Mp4OddSizeProbe。）
    /// </summary>
    static void Mp4SidecarProbe()
    {
        var side = Mp4Encoder.SidecarPath(@"C:\x\闪译录制 2026-09-01 190529.mp4");
        Need(side.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase),
            $"旁路文件后缀不是 .mp4，转码会抛 0x80004005：{side}");
        Need(!side.EndsWith(".mp4.part", StringComparison.OrdinalIgnoreCase),
            $"旁路文件又变回 .mp4.part 了：{side}");
        Need(side != @"C:\x\闪译录制 2026-09-01 190529.mp4",
            "旁路文件跟最终文件同名，转码会直接写进用户看到的那个文件");
        Need(Path.GetFileName(side).Contains(".part", StringComparison.Ordinal),
            $"旁路文件名里看不出是临时文件：{side}");
    }

    /// <summary>
    /// 编出来的 MP4 不能是上下颠倒的。
    ///
    /// 1.7.1 之前就是颠倒的，而上面那些 MP4 探针一项都没红——帧数、时长、
    /// ftyp/moov/mdat 全对，只有每帧的行序反了。原因是 Media Foundation 把
    /// 未压缩 RGB 当成自底向上（bottom-up），而我们喂的是自顶向下的行。
    ///
    /// 造一帧四个角亮度都不同的图，编完解回来比四个角：只验上下会漏掉左右镜像。
    /// 用亮度不用颜色——H.264 是 4:2:0，色度抽样过纯色也会偏，亮度不会。
    /// </summary>
    static void Mp4OrientationProbe()
    {
        if (!Mp4Encoder.Available) return;

        var (dir, paths) = WriteCornerFrames(4);
        try
        {
            var mp4 = Path.Combine(dir, "orient.mp4");
            Task.Run(() => Mp4Encoder.SaveAsync(paths, mp4, 10)).GetAwaiter().GetResult();

            // 先验源帧本身是对的，不然下面红了分不清是谁的锅
            NeedCorners(FlipCheck.Load(paths[0]), "源 PNG");
            NeedCorners(Task.Run(() => FlipCheck.FirstMp4FrameAsync(mp4)).GetAwaiter().GetResult(),
                "MP4 解回来的第一帧");
        }
        finally { Wipe(dir); }
    }

    /// <summary>
    /// 三种格式方向要一致。GIF 和 WebP 走 AnimEncoder / img2webp，不碰
    /// MediaStreamSource，本来就是对的；这一项盯的是「以后谁改了某一条路
    /// 的行序，另外两条还是对的」这种不一致。
    /// </summary>
    static void OrientationAllFormatsProbe()
    {
        var (dir, paths) = WriteCornerFrames(4);
        try
        {
            foreach (var fmt in (RecordFormat[])[RecordFormat.Gif, RecordFormat.Webp, RecordFormat.Mp4])
            {
                if (fmt == RecordFormat.Mp4 && !Mp4Encoder.Available) continue;
                var res = Task.Run(() => AnimEncoder.SaveAsync(
                    paths, Path.Combine(dir, "orient_" + fmt), 10, fmt)).GetAwaiter().GetResult();

                var img = res.Format == RecordFormat.Mp4
                    ? Task.Run(() => FlipCheck.FirstMp4FrameAsync(res.Path)).GetAwaiter().GetResult()
                    : FlipCheck.Load(res.Path);
                NeedCorners(img, $"{res.Format} 的第一帧");
            }
        }
        finally { Wipe(dir); }
    }

    /// <summary>四个角的亮度要还是「左上最亮、右下最暗」。</summary>
    static void NeedCorners(System.Windows.Media.Imaging.BitmapSource img, string what)
    {
        var (tl, tr, bl, br) = FlipCheck.Quadrants(img);
        var got = $"{what} 四角亮度 {tl:0}/{tr:0}/{bl:0}/{br:0}（要 240/160/80/0）";
        // 容差 30：GIF 只有 256 色要量化，H.264 有损，边界还会糊
        Need(Math.Abs(tl - 240) <= 30 && Math.Abs(tr - 160) <= 30
             && Math.Abs(bl - 80) <= 30 && Math.Abs(br - 30) <= 60,
            bl > tl && br > tr ? got + "：上下颠倒了" : got);
    }

    /// <summary>写 n 帧「四角亮度不同」的 PNG。</summary>
    static (string Dir, List<string> Paths) WriteCornerFrames(int n)
    {
        var dir = Path.Combine(Path.GetTempPath(), "FlashTrans.orient." + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var paths = new List<string>();
        for (var i = 0; i < n; i++)
        {
            // 240×160：都是 4 的倍数，这一项要盯的是方向不是对齐
            var p = Path.Combine(dir, $"c{i:D5}.png");
            FlipCheck.Corners(240, 160).SavePng(p);
            paths.Add(p);
        }
        return (dir, paths);
    }

    static void FlipRowsProbe()
    {
        // 3 行 × 每行 2 像素，行内容分别是全 1、全 2、全 3
        const int stride = 8, h = 3;
        var buf = new byte[stride * h];
        for (var y = 0; y < h; y++)
            for (var i = 0; i < stride; i++) buf[y * stride + i] = (byte)(y + 1);

        Mp4Encoder.FlipRows(buf, stride, h);
        Need(buf[0] == 3 && buf[stride] == 2 && buf[2 * stride] == 1,
            $"翻完的行序不对：{buf[0]}/{buf[stride]}/{buf[2 * stride]}");

        Mp4Encoder.FlipRows(buf, stride, h);
        Need(buf[0] == 1 && buf[stride] == 2 && buf[2 * stride] == 3, "翻两次没回到原样");

        // 奇数行时中间那行留在原地，别把它也搬了
        Need(buf.Skip(stride).Take(stride).All(b => b == 2), "中间那行被改坏了");
    }

    static void Mp4FailureCleanupProbe()
    {
        if (!Mp4Encoder.Available) return;

        var (dir, paths) = WriteFrames(1);
        paths.Add(Path.Combine(dir, "missing-frame.png"));
        var outNoExt = Path.Combine(dir, "failed-output");
        try
        {
            try
            {
                Task.Run(() => AnimEncoder.SaveAsync(
                    paths, outNoExt, fps: 10, RecordFormat.Mp4))
                    .GetAwaiter().GetResult();
                throw new InvalidOperationException("无效帧没有让 MP4 编码失败");
            }
            catch (InvalidOperationException) { }

            Need(!File.Exists(outNoExt + ".mp4"), "MP4 失败后留下了最终文件");
            Need(!File.Exists(Mp4Encoder.SidecarPath(outNoExt + ".mp4")),
                "MP4 失败后留下了临时文件");
            Need(!File.Exists(outNoExt + ".webp"), "MP4 失败后偷偷生成了 WebP");
        }
        finally { Wipe(dir); }
    }

    static void Mp4CancellationProbe()
    {
        if (!Mp4Encoder.Available) return;
        var (dir, paths) = WriteCornerFrames(1);
        try
        {
            var final = Path.Combine(dir, "cancelled.mp4");
            byte[] oldFile = [1, 2, 3, 4];
            File.WriteAllBytes(final, oldFile);
            using var cancel = new CancellationTokenSource();
            var frames = Enumerable.Repeat(paths[0], 2000).ToArray();
            var task = Mp4Encoder.SaveAsync(frames, final, 30, ct: cancel.Token);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(Mp4Encoder.SidecarPath(final)) && !task.IsCompleted && wait.Elapsed.TotalSeconds < 5)
                Thread.Sleep(5);
            Need(File.Exists(Mp4Encoder.SidecarPath(final)), "取消探针未等到编码实际创建旁路文件");
            Need(!task.IsCompleted, "取消探针还没介入，编码就已经结束");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            cancel.Cancel();
            var cancelled = false;
            try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelled = true; }
            Need(cancelled, "MP4 取消没有传播 OperationCanceledException");
            Need(elapsed.Elapsed.TotalSeconds < 3, "MP4 取消等待超过 3 秒");
            Need(File.ReadAllBytes(final).SequenceEqual(oldFile), "取消破坏了原来的输出文件");
            Need(!File.Exists(Mp4Encoder.SidecarPath(final)), "取消留下了 MP4 旁路文件");
        }
        finally { Wipe(dir); }
    }

    static void Mp4AudioFallbackProbe()
    {
        if (!Mp4Encoder.Available) return;
        var (dir, paths) = WriteFrames(4);
        try
        {
            var invalidAudio = Path.Combine(dir, "invalid.wav");
            File.WriteAllBytes(invalidAudio, [1, 2, 3, 4]);
            var final = Path.Combine(dir, "fallback.mp4");
            var result = Mp4Encoder.SaveAsync(paths, final, 10, invalidAudio).GetAwaiter().GetResult();
            var (boxes, seconds) = WalkMp4(File.ReadAllBytes(result.Path));
            Need(result.Format == RecordFormat.Mp4 && boxes.Contains("moov") && boxes.Contains("mdat") && seconds > 0,
                "无效音频未安全退回有效视频");
            Need(!File.Exists(Mp4Encoder.SidecarPath(final)) && !Directory.GetFiles(dir, "*.muxed.mp4").Any(),
                "音频失败留下了旁路文件");
        }
        finally { Wipe(dir); }
    }

    /// <summary>
    /// 走一遍 MP4 顶层盒子，并从 moov/mvhd 里读时长。
    ///
    /// mvhd 的布局：版本(1) 标志(3) 创建(4) 修改(4) 时间刻度(4) 时长(4)，
    /// 版本 1 的话创建/修改/时长都是 8 字节。盒子长度和字段都是大端。
    /// </summary>
    static (List<string> Boxes, double Seconds) WalkMp4(byte[] b)
    {
        var boxes = new List<string>();
        double seconds = 0;
        var p = 0;
        while (p + 8 <= b.Length)
        {
            var size = (long)Be32(b, p);
            var type = System.Text.Encoding.ASCII.GetString(b, p + 4, 4);
            var head = 8;
            if (size == 1)
            {
                // 64 位长度，紧跟在类型后面
                if (p + 16 > b.Length) break;
                size = (long)Be32(b, p + 8) << 32 | Be32(b, p + 12);
                head = 16;
            }
            else if (size == 0) size = b.Length - p;   // 到文件尾
            if (size < head || p + size > b.Length) break;

            boxes.Add(type);
            if (type == "moov") seconds = MvhdSeconds(b, p + head, p + (int)size);
            p += (int)size;
        }
        return (boxes, seconds);
    }

    /// <summary>在 moov 的子盒子里找 mvhd，把时长算成秒。</summary>
    static double MvhdSeconds(byte[] b, int from, int to)
    {
        var p = from;
        while (p + 8 <= to)
        {
            var size = (int)Be32(b, p);
            var type = System.Text.Encoding.ASCII.GetString(b, p + 4, 4);
            if (size < 8 || p + size > to) break;
            if (type == "mvhd")
            {
                var v = b[p + 8];
                var q = p + 12;                       // 跳过版本和标志
                q += v == 1 ? 16 : 8;                 // 创建 + 修改
                var scale = Be32(b, q);
                var dur = v == 1 ? (double)((long)Be32(b, q + 4) << 32 | Be32(b, q + 8))
                                 : Be32(b, q + 4);
                return scale == 0 ? 0 : dur / scale;
            }
            p += size;
        }
        return 0;
    }

    static uint Be32(byte[] b, int i)
        => (uint)((b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3]);

    /// <summary>码率和边长对齐这两个纯算法。</summary>
    static void Mp4MathProbe()
    {
        // 吸到 4 的倍数，不是只到偶数：638、1366 这种差 2 的会让编码器抛 0x80004005
        Need(Mp4Encoder.Align4(101) == 100, "101 该吸到 100");
        Need(Mp4Encoder.Align4(100) == 100, "100 本来就对，被改了");
        Need(Mp4Encoder.Align4(102) == 100, "102 该吸到 100");
        Need(Mp4Encoder.Align4(103) == 100, "103 该吸到 100");
        Need(Mp4Encoder.Align4(638) == 636, "638 该吸到 636");
        Need(Mp4Encoder.Align4(1366) == 1364, "1366 该吸到 1364");
        Need(Mp4Encoder.Align4(3) == 0, "3 该吸成 0");
        Need(Mp4Encoder.Align4(0) == 0, "0 被改了");
        foreach (var v in (int[])[2, 66, 478, 1078, 1918, 2559])
            Need(Mp4Encoder.Align4(v) % 4 == 0, $"{v} 吸完不是 4 的倍数");

        // 大区域高帧率也不该超上限，小区域也不该低到糊成一片
        var big = Mp4Encoder.Bitrate(3840, 2160, 30);
        var small = Mp4Encoder.Bitrate(64, 48, 2);
        Need(big <= 40_000_000, $"码率超了上限：{big}");
        Need(small >= 800_000, $"码率低于下限：{small}");
        Need(Mp4Encoder.Bitrate(1920, 1080, 10) > Mp4Encoder.Bitrate(640, 480, 10),
            "大区域的码率该比小区域高");
        // 比帧率要挑个大到不会撞下限的尺寸：640×480 无论几帧都低于 800 kbps，
        // 两边都被夹到下限，比出来一样大——那是下限在起作用，不是算法错了。
        Need(Mp4Encoder.Bitrate(1920, 1080, 10) > Mp4Encoder.Bitrate(1920, 1080, 5),
            "帧率高的码率该更高");
        Need(Mp4Encoder.Bitrate(640, 480, 20) == Mp4Encoder.Bitrate(640, 480, 5),
            "小尺寸该都撞在下限上");
    }
}
