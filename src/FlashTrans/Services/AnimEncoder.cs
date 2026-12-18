using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashTrans.Core;

namespace FlashTrans.Services;

/// <summary>编出来的动图：存到哪儿、什么格式、多大。</summary>
public sealed record AnimResult(string Path, RecordFormat Format, long Bytes)
{
    /// <summary>用户本来想要的格式。跟 Format 不一样就是退过档了。</summary>
    public RecordFormat Wanted { get; init; }

    /// <summary>退档的原因，直接拿去给用户看。没退档就是空的。</summary>
    public string? FellBackWhy { get; init; }

    public bool FellBack => Wanted != Format;
}

/// <summary>
/// 把一串临时位图帧编成动图。
///
/// GIF 这条自己就能编完：LZW 和调色板借 WPF 的 GifBitmapEncoder，它缺的只是
/// 帧延时和循环标记，编完在字节流里补上（见 PatchGif）。
///
/// WebP 这条必须靠外部的 img2webp.exe。WPF 里一个 WebP 编码器都没有，
/// 而且就算系统装了 WebP 解码器（Win10 1809+ 有），那也只解不编；
/// 动图 WebP 还要额外写 VP8X/ANIM/ANMF 这几个容器块，WIC 的编码器接口
/// 压根没有对应的写法。所以找不到那个程序时只能退回 GIF。
/// </summary>
public static class AnimEncoder
{
    /// <summary>img2webp.exe 相对 exe 目录的位置。</summary>
    public const string Img2WebpRelative = @"Assets\tools\img2webp.exe";

    /// <summary>找 img2webp。没有就返回 null，调用方据此退回 GIF。</summary>
    public static string? FindImg2Webp()
    {
        try
        {
            var p = Path.Combine(AppContext.BaseDirectory, Img2WebpRelative);
            return File.Exists(p) ? p : null;
        }
        catch { return null; }
    }

    public static bool WebpAvailable => FindImg2Webp() is not null;

    /// <summary>GIF 的延时单位是 1/100 秒，WebP 的是毫秒。</summary>
    internal static int DelayCentis(int fps)
        => Math.Max(2, (int)Math.Round(100.0 / Math.Max(1, fps)));

    /// <summary>
    /// GIF 只能用厘秒记录延时。用累计时间取整，让 60 fps 在 1/2 厘秒之间交错，
    /// 而不是把每一帧都粗暴地固定成 2 厘秒。
    /// </summary>
    internal static int GifDelayCentis(int fps, int frameIndex)
    {
        fps = Math.Max(1, fps);
        frameIndex = Math.Max(0, frameIndex);
        var start = Math.Round(frameIndex * 100.0 / fps, MidpointRounding.AwayFromZero);
        var end = Math.Round((frameIndex + 1) * 100.0 / fps, MidpointRounding.AwayFromZero);
        return Math.Max(1, (int)(end - start));
    }

    internal static int DelayMillis(int fps)
        => Math.Max(10, (int)Math.Round(1000.0 / Math.Max(1, fps)));

    /// <summary>
    /// 把 frames（按顺序的临时位图路径）编成一张动图，存到 outPath 去掉扩展名之后
    /// 加上真正的后缀。返回实际存成了什么。
    /// audioPath: 可选的音频文件路径（只对 MP4 有效）。
    /// ct: 用户取消录制时中断编码。三条路都会把已经写出去的半成品删掉，
    /// 抛 OperationCanceledException 给调用方。
    /// </summary>
    public static async Task<AnimResult> SaveAsync(
        IReadOnlyList<string> frames, string outNoExt, int fps, RecordFormat want,
        string? audioPath = null, CancellationToken ct = default)
    {
        if (frames.Count == 0) throw new InvalidOperationException("没有帧可以编码。");
        ct.ThrowIfCancellationRequested();

        var dir = Path.GetDirectoryName(outNoExt);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // MP4 走系统自带的 H.264 编码器。编码失败时不能静默改成另一种格式，
        // 否则用户会同时看到一个空 MP4 和一个自己没选的 WebP。
        if (want == RecordFormat.Mp4)
        {
            var mp4Path = outNoExt + ".mp4";
            try
            {
                var m = await Mp4Encoder.SaveAsync(frames, mp4Path, fps, audioPath, ct);
                return m with { Wanted = want };
            }
            catch (OperationCanceledException)
            {
                throw;   // 用户取消的，不是编码失败，别包成 InvalidOperationException
            }
            catch (Exception ex)
            {
                Log.Error("编 MP4 失败，未生成替代文件", ex);
                throw new InvalidOperationException("MP4 编码失败：" + ex.Message, ex);
            }
        }

        if (want == RecordFormat.Webp) return await SaveWebpOrGifAsync(frames, outNoExt, fps, ct);
        return (await SaveGifAsync(frames, outNoExt + ".gif", fps, ct)) with { Wanted = want };
    }

    /// <summary>WebP，没有 img2webp 就 GIF。</summary>
    static async Task<AnimResult> SaveWebpOrGifAsync(
        IReadOnlyList<string> frames, string outNoExt, int fps, CancellationToken ct)
    {
        var tool = FindImg2Webp();
        if (tool is null)
        {
            // 不是错误：绿色版被人只拷了个 exe 走也会走到这儿。
            Log.Warn($"没找到 {Img2WebpRelative}，这次录制改存 GIF。");
            var g = await SaveGifAsync(frames, outNoExt + ".gif", fps, ct);
            return g with { Wanted = RecordFormat.Webp, FellBackWhy = "没找到 img2webp" };
        }
        var w = await SaveWebpAsync(tool, frames, outNoExt + ".webp", fps, ct);
        return w with { Wanted = RecordFormat.Webp };
    }

    /// <summary>
    /// 调 img2webp 编动图 WebP。
    ///
    /// 帧名只传文件名，工作目录设成帧所在的临时目录：300 帧的绝对路径拼起来
    /// 能有两三万字符，逼近命令行长度上限，超了之后的表现是「参数被截断」，
    /// 排查起来很难看出原因。
    /// 参数用 ArgumentList 一项一项给，转义交给运行库——路径里有空格是常态。
    /// </summary>
    static async Task<AnimResult> SaveWebpAsync(
        string tool, IReadOnlyList<string> frames, string outPath, int fps, CancellationToken ct)
    {
        outPath = Path.GetFullPath(outPath);
        var temporary = outPath + ".part-" + Guid.NewGuid().ToString("N") + ".webp";
        var work = Path.GetDirectoryName(frames[0]) ?? AppContext.BaseDirectory;

        var psi = new ProcessStartInfo
        {
            FileName = tool,
            WorkingDirectory = work,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        // 启用混合有损/无损选择：文字与纯色界面自动走无损保清晰，照片/渐变走有损 q=76 控体积。
        // 不再传 -min_size：它会让编码器反复穷举关键帧和处置方式，实测含照片/渐变画面耗时暴涨 20~30 倍，
        // 而 -mixed -q 76 -m 2 在界面样例体积一致、照片样例体积更小且画质几乎无差异。
        psi.ArgumentList.Add("-mixed");
        psi.ArgumentList.Add("-loop");
        psi.ArgumentList.Add("0");            // 0 = 一直循环
        psi.ArgumentList.Add("-lossy");
        psi.ArgumentList.Add("-q");
        psi.ArgumentList.Add("76");
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(temporary);
        // 判重需要读文件，放到后台，编码准备期间浮条仍能响应取消和拖动。
        var frameTimings = await Task.Run(() => WebpFrames(frames, fps, ct), ct);
        var duration = -1;
        foreach (var frame in frameTimings)
        {
            if (frame.DurationMs != duration)
            {
                duration = frame.DurationMs;
                psi.ArgumentList.Add("-d");
                psi.ArgumentList.Add(duration.ToString());
            }
            psi.ArgumentList.Add(Path.GetFileName(frame.Path));
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("启动 img2webp 失败。");

        // 两个流都要读。只读一个的话另一个的缓冲写满就卡住不动了。
        var errTask = proc.StandardError.ReadToEndAsync();
        var outTask = proc.StandardOutput.ReadToEndAsync();
        // 看门狗和用户的取消并成一个：两者都得能把这个外部进程弄下去。
        using var kill = CancellationTokenSource.CreateLinkedTokenSource(ct);
        kill.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            try { await proc.WaitForExitAsync(kill.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // 必须等进程释放文件句柄后再清理，否则取消时可能遗留半成品。
                await proc.WaitForExitAsync();
                await Task.WhenAll(errTask, outTask);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("img2webp 跑太久了，已经中断。");
            }

            var err = (await errTask).Trim();
            _ = await outTask;
            if (proc.ExitCode != 0 || !File.Exists(temporary))
                throw new InvalidOperationException(
                    $"img2webp 失败（退出码 {proc.ExitCode}）{(err.Length > 0 ? "：" + err : "")}");

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, outPath, overwrite: true);
            return new AnimResult(outPath, RecordFormat.Webp, new FileInfo(outPath).Length);
        }
        finally { DeleteTemporary(temporary); }
    }

    static async Task<AnimResult> SaveGifAsync(
        IReadOnlyList<string> frames, string outPath, int fps, CancellationToken ct)
    {
        var temporary = outPath + ".part-" + Guid.NewGuid().ToString("N") + ".gif";
        try
        {
            await Task.Run(() => BuildGif(frames, temporary, fps, ct), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, outPath, overwrite: true);
        }
        finally { DeleteTemporary(temporary); }
        return new AnimResult(outPath, RecordFormat.Gif, new FileInfo(outPath).Length);
    }

    static void DeleteTemporary(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log.Warn("删动图临时文件失败：" + ex.Message); }
    }

    internal static List<(string Path, int DurationMs)> WebpFrames(
        IReadOnlyList<string> frames, int fps, CancellationToken ct = default)
    {
        var result = new List<(string Path, int DurationMs)>();
        fps = Math.Max(1, fps);
        var frameIndex = 0;
        long previousLength = -1;
        byte[]? previousBytes = null;
        foreach (var path in frames)
        {
            ct.ThrowIfCancellationRequested();
            // 按累计时间取整，60 帧仍是一秒，合并静止画面也不会累积取整误差。
            var delay = Math.Max(1, (int)(Math.Round((frameIndex + 1) * 1000.0 / fps)
                - Math.Round(frameIndex * 1000.0 / fps)));
            frameIndex++;
            if (result.Count > 0 && path == result[^1].Path)
            {
                result[^1] = (path, checked(result[^1].DurationMs + delay));
                continue;
            }
            var length = new FileInfo(path).Length;
            byte[]? bytes = null;
            var same = false;
            if (length == previousLength && result.Count > 0)
            {
                previousBytes ??= File.ReadAllBytes(result[^1].Path);
                bytes = File.ReadAllBytes(path);
                same = bytes.AsSpan().SequenceEqual(previousBytes);
            }
            // 只合并逐字节相同的连续帧，累计其停留时间；不合并相似画面，不改变播放速度。
            if (same) result[^1] = (result[^1].Path, checked(result[^1].DurationMs + delay));
            else
            {
                result.Add((path, delay));
                previousLength = length;
                previousBytes = bytes;
            }
        }
        return result;
    }

    /// <summary>
    /// 拼一张动图 GIF。
    ///
    /// 为什么不把所有帧交给一个 GifBitmapEncoder：它要等 Save 时才写，
    /// 在那之前全部帧都得在内存里。录一块 2560×1440 的区域、300 帧，
    /// 光源位图就是 4GB 出头，直接 OOM。
    /// 每帧单独编码后顺序写入；仅保留有界的待写队列，不会把整段录制解码进内存。
    /// 附带的好处是每帧带自己的局部调色板（WIC 按这一帧的实际颜色挑），
    /// 比所有帧共用一个全局调色板少很多色带。
    /// </summary>
    internal static void BuildGif(
        IReadOnlyList<string> frames, string outPath, int fps, CancellationToken ct = default)
    {
        if (frames.Count == 0) throw new InvalidOperationException("没有帧可以编码。");
        ct.ThrowIfCancellationRequested();

        var firstBytes = File.ReadAllBytes(frames[0]);
        var firstRaw = DecodeBgraFrame(firstBytes, ct);
        var width = firstRaw.Width;
        var height = firstRaw.Height;
        var pixelCount = checked(width * height);
        var parallelism = GifEncodingParallelism(width, height);

        // 后台预解码 PNG（受并行度/内存预算限制），消除主编码循环等待磁盘与 PNG 解码的空转。
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new Queue<Task<DecodedRawFrame>>();
        var previousBytes = firstBytes;
        var previousTask = Task.FromResult(firstRaw);
        var next = 1;

        var canvas = ArrayPool<uint>.Shared.Rent(pixelCount);
        using var encoder = new GifFrameBuilder(width, height);
        DecodedRawFrame? activeDecoded = firstRaw;

        try
        {
            var firstEncoded = encoder.EncodeFirst(firstRaw.Rgb, canvas, ct);
            var last = firstEncoded;
            var left = 0;
            var top = 0;
            var delay = GifDelayCentis(fps, 0);
            var frameIndex = 1;

            using var fs = File.Create(outPath);
            WriteGifHeader(fs, width, height);

            while (next < frames.Count || pending.Count > 0)
            {
                while (next < frames.Count && pending.Count < parallelism)
                {
                    ct.ThrowIfCancellationRequested();
                    if (frames[next] != frames[next - 1])
                    {
                        var bytes = File.ReadAllBytes(frames[next]);
                        if (!bytes.AsSpan().SequenceEqual(previousBytes))
                            previousTask = Task.Run(() => DecodeBgraFrame(bytes, workers.Token), workers.Token);
                        previousBytes = bytes;
                    }
                    next++;
                    pending.Enqueue(previousTask);
                }

                var current = pending.Dequeue().GetAwaiter().GetResult();
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(current, activeDecoded))
                {
                    activeDecoded?.Dispose();
                    activeDecoded = current;
                }
                if (current.Width != width || current.Height != height)
                    throw new InvalidOperationException("录制帧尺寸不一致，无法保存动图。");

                var nextDelay = GifDelayCentis(fps, frameIndex++);
                var bounds = GifChangedBounds(canvas, current.Rgb, width, height, ct);
                if (bounds.IsEmpty)
                {
                    delay += nextDelay;
                    // GIF 延时是 16 位，超长静止段拆开写，不能截断成快放。
                    while (delay > ushort.MaxValue)
                    {
                        WriteGifFrame(fs, last, ushort.MaxValue, left, top);
                        delay -= ushort.MaxValue;
                    }
                    continue;
                }

                var encoded = encoder.EncodeDelta(current.Rgb, canvas, bounds, ct);
                if (encoded is null)
                {
                    // 量化后与画布逐像素一致，同样合并进当前帧延时。
                    delay += nextDelay;
                    while (delay > ushort.MaxValue)
                    {
                        WriteGifFrame(fs, last, ushort.MaxValue, left, top);
                        delay -= ushort.MaxValue;
                    }
                    continue;
                }

                WriteGifFrame(fs, last, delay, left, top);
                left = bounds.X;
                top = bounds.Y;
                last = encoded;
                delay = nextDelay;
            }
            WriteGifFrame(fs, last, delay, left, top);
            fs.WriteByte(0x3B);
        }
        finally
        {
            workers.Cancel();
            try { Task.WhenAll(pending).GetAwaiter().GetResult(); }
            catch { /* 原始错误由消费队列的调用保留。 */ }
            while (pending.Count > 0)
            {
                var task = pending.Dequeue();
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
            }
            if (previousTask.IsCompletedSuccessfully) previousTask.Result.Dispose();
            activeDecoded?.Dispose();
            ArrayPool<uint>.Shared.Return(canvas);
        }
    }

    internal static int GifEncodingParallelism(int width, int height)
    {
        var cpu = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        // 解码与编码工作区都需要内存；4K 帧不会同时铺开多个大位图。
        var perFrame = Math.Max(1, (long)width * height * 16);
        return Math.Max(1, (int)Math.Min(cpu, 96L * 1024 * 1024 / perFrame));
    }

    sealed class DecodedRawFrame(int width, int height, uint[] rgb) : IDisposable
    {
        int _disposed;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public uint[] Rgb { get; } = rgb;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ArrayPool<uint>.Shared.Return(Rgb);
        }
    }

    static DecodedRawFrame DecodeBgraFrame(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = new MemoryStream(bytes, writable: false);
        var source = BitmapDecoder.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var pixelCount = checked(width * height);
        // 从池中租用整帧像素数组，避免多帧录制反复在 LOH 分配与回收。
        var rgb = ArrayPool<uint>.Shared.Rent(pixelCount);
        try
        {
            var format = source.Format;
            if (format == PixelFormats.Bgr24 || format == PixelFormats.Rgb24)
            {
                // 临时帧本身是 24 位 RGB PNG：直接解码打包成 0x00RRGGBB，免去 FormatConvertedBitmap 二次分配。
                var stride24 = checked(width * 3);
                var raw24 = ArrayPool<byte>.Shared.Rent(checked(stride24 * height));
                try
                {
                    source.CopyPixels(raw24, stride24, 0);
                    var isRgb = format == PixelFormats.Rgb24;
                    Pack24ToBgrUint(raw24, rgb, pixelCount, isRgb);
                }
                finally { ArrayPool<byte>.Shared.Return(raw24); }
            }
            else
            {
                BitmapSource bgra = format == PixelFormats.Bgra32
                    ? source
                    : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                bgra.CopyPixels(rgb, checked(width * 4), 0);
                var i = 0;
                if (System.Numerics.Vector.IsHardwareAccelerated && pixelCount >= Vector<uint>.Count)
                {
                    var mask = new Vector<uint>(0x00FFFFFFu);
                    var vec = MemoryMarshal.Cast<uint, Vector<uint>>(rgb.AsSpan(0, pixelCount));
                    for (var v = 0; v < vec.Length; v++) vec[v] &= mask;
                    i = vec.Length * Vector<uint>.Count;
                }
                for (; i < pixelCount; i++) rgb[i] &= 0x00FFFFFFu;
            }
            ct.ThrowIfCancellationRequested();
            return new DecodedRawFrame(width, height, rgb);
        }
        catch
        {
            ArrayPool<uint>.Shared.Return(rgb);
            throw;
        }
    }

    static unsafe void Pack24ToBgrUint(byte[] src24, uint[] dst, int pixelCount, bool isRgb)
    {
        fixed (byte* srcPtr = src24)
        fixed (uint* dstPtr = dst)
        {
            var p = srcPtr;
            if (isRgb)
            {
                for (var i = 0; i < pixelCount; i++, p += 3)
                    dstPtr[i] = (uint)(p[2] | (p[1] << 8) | (p[0] << 16));
            }
            else
            {
                for (var i = 0; i < pixelCount; i++, p += 3)
                    dstPtr[i] = (uint)(p[0] | (p[1] << 8) | (p[2] << 16));
            }
        }
    }

    static Int32Rect GifChangedBounds(uint[] previous, uint[] current, int width, int height, CancellationToken ct)
    {
        if (ReferenceEquals(previous, current)) return Int32Rect.Empty;
        var pixelCount = checked(width * height);
        var before = previous.AsSpan(0, pixelCount);
        var after = current.AsSpan(0, pixelCount);
        var left = width;
        var right = -1;
        var top = height;
        var bottom = -1;
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = y * width;
            if (before.Slice(row, width).SequenceEqual(after.Slice(row, width))) continue;
            top = Math.Min(top, y);
            bottom = y;
            var x = 0;
            while (before[row + x] == after[row + x]) x++;
            left = Math.Min(left, x);
            x = width - 1;
            while (before[row + x] == after[row + x]) x--;
            right = Math.Max(right, x);
        }
        return right < 0 ? Int32Rect.Empty : new Int32Rect(left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>
    /// 复用工作缓冲区的单帧 GIF 量化 + LZW 编码器：
    /// 1) 颜色数 ≤ 255/256（代码/界面录屏常态）走零失真精确调色板，文字锐利且无抖动噪点；
    /// 2) 超过 255 色（照片/渐变/视频）走 5-bit 直方图 + 8-bit 精确质心 Median-Cut；
    /// 3) 增量帧里与画布一致的静止像素全部写成透明索引，配合 LZW 极大压缩体积且逐像素无漂移。
    /// </summary>
    sealed class GifFrameBuilder : IDisposable
    {
        const int ExactTableSize = 1024;
        const int ExactTableMask = ExactTableSize - 1;
        const int HistSize = 32768; // 32 * 32 * 32
        const int LzwHashSize = 8192;
        const int LzwHashMask = LzwHashSize - 1;
        static readonly IComparer<int> CompareRed = Comparer<int>.Create((a, b) => (a >> 10).CompareTo(b >> 10));
        static readonly IComparer<int> CompareGreen = Comparer<int>.Create((a, b) => ((a >> 5) & 31).CompareTo((b >> 5) & 31));
        static readonly IComparer<int> CompareBlue = Comparer<int>.Create((a, b) => (a & 31).CompareTo(b & 31));

        readonly int _canvasWidth;
        readonly int _canvasHeight;
        readonly uint[] _exactKeys = new uint[ExactTableSize];
        readonly byte[] _exactVals = new byte[ExactTableSize];
        readonly int[] _exactGen = new int[ExactTableSize];
        int _exactRunGen;

        // 常见纯色/代码/界面录屏颜色数 ≤ 255，不触发 Median-Cut；按需延迟分配直方图，省掉 1.15MB LOH 分配。
        int[] _histCount = null!;
        long[] _histR = null!;
        long[] _histG = null!;
        long[] _histB = null!;
        int[] _histGen = null!;
        int[] _occupiedBins = null!;
        byte[] _binToPal = null!;
        int _histRunGen;

        readonly int[] _lzwKeys = new int[LzwHashSize];
        readonly short[] _lzwVals = new short[LzwHashSize];
        readonly int[] _lzwGen = new int[LzwHashSize];
        int _lzwRunGen;

        readonly byte[] _indices;
        bool _disposed;
        readonly byte[] _lzwBlock = new byte[256];
        readonly MemoryStream _lzwStream = new(65536);

        public GifFrameBuilder(int width, int height)
        {
            _canvasWidth = width;
            _canvasHeight = height;
            _indices = ArrayPool<byte>.Shared.Rent(checked(width * height));
        }

        public GifFrameParts EncodeFirst(uint[] current, uint[] canvas, CancellationToken ct)
        {
            var rect = new Int32Rect(0, 0, _canvasWidth, _canvasHeight);
            return EncodeRegion(current, canvas, rect, useTransparency: false, ct)
                ?? throw new InvalidOperationException("首帧未能编码为有效 GIF。");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ArrayPool<byte>.Shared.Return(_indices);
            _lzwStream.Dispose();
        }

        void EnsureHistogram()
        {
            if (_histCount is not null) return;
            _histCount = new int[HistSize];
            _histR = new long[HistSize];
            _histG = new long[HistSize];
            _histB = new long[HistSize];
            _histGen = new int[HistSize];
            _occupiedBins = new int[HistSize];
            _binToPal = new byte[HistSize];
        }

        public GifFrameParts? EncodeDelta(uint[] current, uint[] canvas, Int32Rect bounds, CancellationToken ct)
            => EncodeRegion(current, canvas, bounds, useTransparency: true, ct);

        GifFrameParts? EncodeRegion(uint[] current, uint[] canvas, Int32Rect rect, bool useTransparency, CancellationToken ct)
        {
            var w = rect.Width;
            var h = rect.Height;
            var maxColors = useTransparency ? 255 : 256;

            // 单遍推测式零失真精确索引（绝大多数 UI/文档/代码屏幕变化都 ≤ 255 色）：
            // 边建调色板边写 _indices；只有超出 maxColors 才退回 Median-Cut。
            // 透明色索引固定在 255（增量帧总是有 0..uniqueCount-1 与透明索引，若颜色数更少则下面重映射到 colorCount）。
            var gen = ++_exactRunGen;
            var paletteBgr = new uint[256];
            var uniqueCount = 0;
            var overflow = false;
            var anyChanged = false;
            var idxPos = 0;

            for (var y = 0; y < h && !overflow; y++)
            {
                ct.ThrowIfCancellationRequested();
                var srcRow = (rect.Y + y) * _canvasWidth + rect.X;
                for (var x = 0; x < w; x++)
                {
                    var p = srcRow + x;
                    var c = current[p];
                    if (useTransparency && c == canvas[p])
                    {
                        _indices[idxPos++] = 255;
                        continue;
                    }
                    anyChanged = true;
                    var slot = HashColor(c) & ExactTableMask;
                    byte palIndex = 0;
                    while (true)
                    {
                        if (_exactGen[slot] != gen)
                        {
                            if (uniqueCount >= maxColors) { overflow = true; break; }
                            _exactGen[slot] = gen;
                            _exactKeys[slot] = c;
                            palIndex = (byte)uniqueCount;
                            _exactVals[slot] = palIndex;
                            paletteBgr[uniqueCount++] = c;
                            break;
                        }
                        if (_exactKeys[slot] == c)
                        {
                            palIndex = _exactVals[slot];
                            break;
                        }
                        slot = (slot + 1) & ExactTableMask;
                    }
                    if (overflow) break;
                    _indices[idxPos++] = palIndex;
                }
            }

            if (useTransparency && !anyChanged) return null;

            int colorCount;
            int transparentIndex;
            if (!overflow)
            {
                colorCount = uniqueCount;
                transparentIndex = useTransparency ? colorCount : -1;
                if (useTransparency && transparentIndex != 255)
                {
                    var ti = (byte)transparentIndex;
                    var total = w * h;
                    for (var i = 0; i < total; i++)
                        if (_indices[i] == 255) _indices[i] = ti;
                }
                // 更新画布像素（直接整行拷贝，增量帧变化处已写入 current[p]，静止处原值相等）
                for (var y = 0; y < h; y++)
                {
                    var srcRow = (rect.Y + y) * _canvasWidth + rect.X;
                    Array.Copy(current, srcRow, canvas, srcRow, w);
                }
            }
            else
            {
                // 超过 255 色：用 5-bit RGB 分桶 + 8-bit 精确质心 Median-Cut 量化变化像素。
                colorCount = QuantizeMedianCut(current, canvas, rect, useTransparency, maxColors, paletteBgr, ct);
                transparentIndex = useTransparency ? colorCount : -1;
                idxPos = 0;
                var stillChanged = false;
                for (var y = 0; y < h; y++)
                {
                    ct.ThrowIfCancellationRequested();
                    var srcRow = (rect.Y + y) * _canvasWidth + rect.X;
                    for (var x = 0; x < w; x++)
                    {
                        var p = srcRow + x;
                        var c = current[p];
                        if (useTransparency && c == canvas[p])
                        {
                            _indices[idxPos++] = (byte)transparentIndex;
                            continue;
                        }
                        var bin = Bin5(c);
                        var pi = _binToPal[bin];
                        var quantized = paletteBgr[pi];
                        if (useTransparency && quantized == canvas[p])
                        {
                            _indices[idxPos++] = (byte)transparentIndex;
                            continue;
                        }
                        stillChanged = true;
                        _indices[idxPos++] = pi;
                        canvas[p] = quantized;
                    }
                }
                if (useTransparency && !stillChanged) return null;
            }

            var totalEntries = Math.Max(2, colorCount + (useTransparency ? 1 : 0));
            var paletteBits = 1;
            while ((1 << paletteBits) < totalEntries) paletteBits++;
            paletteBits = Math.Clamp(paletteBits, 2, 8);
            var palSize = 1 << paletteBits;
            var paletteBytes = new byte[palSize * 3];
            for (var i = 0; i < colorCount; i++)
            {
                var c = paletteBgr[i];
                // current 像素来自小端 BGRA：低字节 B、次字节 G、高字节 R。
                paletteBytes[i * 3] = (byte)(c >> 16);
                paletteBytes[i * 3 + 1] = (byte)(c >> 8);
                paletteBytes[i * 3 + 2] = (byte)c;
            }

            var lzw = EncodeLzw(_indices.AsSpan(0, w * h), paletteBits);
            return new GifFrameParts(w, h, paletteBytes, paletteBits, false, lzw, transparentIndex);
        }

        int QuantizeMedianCut(
            uint[] current, uint[] canvas, Int32Rect rect, bool useTransparency, int maxColors, uint[] paletteBgr, CancellationToken ct)
        {
            EnsureHistogram();
            var gen = ++_histRunGen;
            var occupiedCount = 0;
            for (var y = 0; y < rect.Height; y++)
            {
                ct.ThrowIfCancellationRequested();
                var srcRow = (rect.Y + y) * _canvasWidth + rect.X;
                for (var x = 0; x < rect.Width; x++)
                {
                    var p = srcRow + x;
                    var c = current[p];
                    if (useTransparency && c == canvas[p]) continue;
                    var bin = Bin5(c);
                    if (_histGen[bin] != gen)
                    {
                        _histGen[bin] = gen;
                        _histCount[bin] = 0;
                        _histR[bin] = 0;
                        _histG[bin] = 0;
                        _histB[bin] = 0;
                        _occupiedBins[occupiedCount++] = bin;
                    }
                    _histCount[bin]++;
                    _histR[bin] += (c >> 16) & 0xFF;
                    _histG[bin] += (c >> 8) & 0xFF;
                    _histB[bin] += c & 0xFF;
                }
            }

            var boxes = new List<(int Start, int Length, long Weight, int Range)>(maxColors)
            {
                MeasureBox(0, occupiedCount)
            };

            while (boxes.Count < maxColors)
            {
                var bestIdx = -1;
                long bestScore = 0;
                for (var i = 0; i < boxes.Count; i++)
                {
                    var b = boxes[i];
                    if (b.Length <= 1 || b.Range <= 0) continue;
                    var score = b.Weight * b.Range;
                    if (score > bestScore) { bestScore = score; bestIdx = i; }
                }
                if (bestIdx < 0) break;

                var box = boxes[bestIdx];
                var axis = DominantAxis(box.Start, box.Length);
                Array.Sort(_occupiedBins, box.Start, box.Length, axis switch
                {
                    0 => CompareRed,
                    1 => CompareGreen,
                    _ => CompareBlue,
                });

                long half = box.Weight / 2;
                long acc = 0;
                var split = box.Start + 1;
                for (var i = box.Start; i < box.Start + box.Length - 1; i++)
                {
                    acc += _histCount[_occupiedBins[i]];
                    split = i + 1;
                    if (acc >= half) break;
                }

                boxes[bestIdx] = MeasureBox(box.Start, split - box.Start);
                boxes.Add(MeasureBox(split, box.Start + box.Length - split));
            }

            var count = boxes.Count;
            for (var i = 0; i < count; i++)
            {
                var b = boxes[i];
                long sumR = 0, sumG = 0, sumB = 0, total = 0;
                for (var j = b.Start; j < b.Start + b.Length; j++)
                {
                    var bin = _occupiedBins[j];
                    sumR += _histR[bin];
                    sumG += _histG[bin];
                    sumB += _histB[bin];
                    total += _histCount[bin];
                    _binToPal[bin] = (byte)i;
                }
                var r = (uint)Math.Clamp((sumR + total / 2) / Math.Max(1, total), 0, 255);
                var g = (uint)Math.Clamp((sumG + total / 2) / Math.Max(1, total), 0, 255);
                var bl = (uint)Math.Clamp((sumB + total / 2) / Math.Max(1, total), 0, 255);
                paletteBgr[i] = (r << 16) | (g << 8) | bl;
            }
            return count;
        }

        (int Start, int Length, long Weight, int Range) MeasureBox(int start, int length)
        {
            int minR = 31, maxR = 0, minG = 31, maxG = 0, minB = 31, maxB = 0;
            long weight = 0;
            for (var i = start; i < start + length; i++)
            {
                var bin = _occupiedBins[i];
                var r = bin >> 10;
                var g = (bin >> 5) & 31;
                var b = bin & 31;
                if (r < minR) minR = r; if (r > maxR) maxR = r;
                if (g < minG) minG = g; if (g > maxG) maxG = g;
                if (b < minB) minB = b; if (b > maxB) maxB = b;
                weight += _histCount[bin];
            }
            var range = Math.Max(maxR - minR, Math.Max(maxG - minG, maxB - minB));
            return (start, length, weight, range);
        }

        int DominantAxis(int start, int length)
        {
            int minR = 31, maxR = 0, minG = 31, maxG = 0, minB = 31, maxB = 0;
            for (var i = start; i < start + length; i++)
            {
                var bin = _occupiedBins[i];
                var r = bin >> 10;
                var g = (bin >> 5) & 31;
                var b = bin & 31;
                if (r < minR) minR = r; if (r > maxR) maxR = r;
                if (g < minG) minG = g; if (g > maxG) maxG = g;
                if (b < minB) minB = b; if (b > maxB) maxB = b;
            }
            int dr = maxR - minR, dg = maxG - minG, db = maxB - minB;
            if (dr >= dg && dr >= db) return 0;
            return dg >= db ? 1 : 2;
        }

        static int HashColor(uint c) => (int)((c * 2654435761u) >> 22);

        static int Bin5(uint c)
        {
            var r = (int)((c >> 19) & 31);
            var g = (int)((c >> 11) & 31);
            var b = (int)((c >> 3) & 31);
            return (r << 10) | (g << 5) | b;
        }

        /// <summary>GIF89a 标准可变长 LZW 编码（O(1) 哈希表复位，零额外堆分配）。</summary>
        byte[] EncodeLzw(ReadOnlySpan<byte> indices, int minCodeSize)
        {
            minCodeSize = Math.Max(2, minCodeSize);
            var clearCode = 1 << minCodeSize;
            var eoiCode = clearCode + 1;
            var codeSize = minCodeSize + 1;
            var nextCode = eoiCode + 1;
            var gen = ++_lzwRunGen;

            _lzwStream.SetLength(0);
            _lzwStream.WriteByte((byte)minCodeSize);

            var block = _lzwBlock;
            var blockLen = 0;
            var bitBuf = 0;
            var bitCount = 0;

            void WriteCode(int code, int bits)
            {
                bitBuf |= code << bitCount;
                bitCount += bits;
                while (bitCount >= 8)
                {
                    block[++blockLen] = (byte)bitBuf;
                    bitBuf >>= 8;
                    bitCount -= 8;
                    if (blockLen == 255)
                    {
                        block[0] = 255;
                        _lzwStream.Write(block, 0, 256);
                        blockLen = 0;
                    }
                }
            }

            WriteCode(clearCode, codeSize);
            if (indices.Length > 0)
            {
                var prefix = (int)indices[0];
                for (var i = 1; i < indices.Length; i++)
                {
                    var k = indices[i];
                    var key = (prefix << 8) | k;
                    var slot = (int)(((uint)key * 2654435761u) >> 19) & LzwHashMask;
                    var found = -1;
                    while (_lzwGen[slot] == gen)
                    {
                        if (_lzwKeys[slot] == key) { found = _lzwVals[slot]; break; }
                        slot = (slot + 1) & LzwHashMask;
                    }
                    if (found >= 0)
                    {
                        prefix = found;
                        continue;
                    }
                    WriteCode(prefix, codeSize);
                    if (nextCode < 4096)
                    {
                        _lzwGen[slot] = gen;
                        _lzwKeys[slot] = key;
                        _lzwVals[slot] = (short)nextCode;
                        if (nextCode == (1 << codeSize) && codeSize < 12) codeSize++;
                        nextCode++;
                    }
                    else
                    {
                        WriteCode(clearCode, codeSize);
                        gen = ++_lzwRunGen;
                        codeSize = minCodeSize + 1;
                        nextCode = eoiCode + 1;
                    }
                    prefix = k;
                }
                WriteCode(prefix, codeSize);
            }
            WriteCode(eoiCode, codeSize);
            if (bitCount > 0)
            {
                block[++blockLen] = (byte)bitBuf;
                if (blockLen == 255)
                {
                    block[0] = 255;
                    _lzwStream.Write(block, 0, 256);
                    blockLen = 0;
                }
            }
            if (blockLen > 0)
            {
                block[0] = (byte)blockLen;
                _lzwStream.Write(block, 0, blockLen + 1);
            }
            _lzwStream.WriteByte(0x00); // 数据子块结束符
            return _lzwStream.ToArray();
        }
    }

    /// <summary>从一张单帧 GIF 里抠出来的东西：调色板加 LZW 码流，能直接接到动图里去。</summary>
    internal sealed record GifFrameParts(
        int Width, int Height, byte[] Palette, int PaletteBits, bool Interlaced, byte[] Lzw, int TransparentIndex = -1);

    /// <summary>
    /// 读一帧。OnLoad 是必须的：默认的延迟加载会把流一直握着，
    /// 我们这儿读完就要删临时文件。
    /// </summary>
    internal static BitmapSource LoadFrame(string path)
    {
        using var fs = File.OpenRead(path);
        var f = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        f.Freeze();
        return f;
    }

    /// <summary>
    /// 拆一张单帧 GIF：走到图像描述符，把调色板和 LZW 码流原样抠出来。
    /// 码流不用重新压——调色板索引跟调色板放在全局还是局部无关，
    /// 所以后面可以把它当局部调色板接到动图里去。
    /// </summary>
    internal static GifFrameParts? SplitSingleGif(byte[] g)
    {
        if (g.Length < 13 || g[0] != 'G' || g[1] != 'I' || g[2] != 'F') return null;

        var p = 10;
        var packed = g[p];
        p = 13;
        byte[] global = [];
        var globalBits = (packed & 0x07) + 1;
        if ((packed & 0x80) != 0)
        {
            var n = 3 * (1 << globalBits);
            if (p + n > g.Length) return null;
            global = g[p..(p + n)];
            p += n;
        }

        while (p < g.Length)
        {
            var b = g[p];
            if (b == 0x3B) return null;                    // 走到结尾也没有图像块
            if (b == 0x21)                                  // 扩展块，跳过
            {
                p += 2;                                     // introducer + label
                p = SkipSubBlocks(g, p);
                continue;
            }
            if (b != 0x2C) return null;                     // 不认识的块，别猜

            if (p + 10 > g.Length) return null;
            var w = g[p + 5] | (g[p + 6] << 8);
            var h = g[p + 7] | (g[p + 8] << 8);
            var ip = g[p + 9];
            p += 10;

            var pal = global;
            var bits = globalBits;
            if ((ip & 0x80) != 0)                           // 有局部调色板，优先用
            {
                bits = (ip & 0x07) + 1;
                var n = 3 * (1 << bits);
                if (p + n > g.Length) return null;
                pal = g[p..(p + n)];
                p += n;
            }
            if (pal.Length == 0) return null;

            var start = p;
            p++;                                            // LZW 最小码长
            p = SkipSubBlocks(g, p);
            return new GifFrameParts(w, h, pal, bits, (ip & 0x40) != 0, g[start..p]);
        }
        return null;
    }

    /// <summary>跳过一串数据子块，返回结尾那个 0 之后的位置。</summary>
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

    /// <summary>
    /// 画布头。不写全局调色板：每帧自带局部的，写了也用不上。
    /// 后面紧跟 NETSCAPE2.0 那个扩展块——没有它，GIF 只播一遍就停在最后一帧，
    /// 这是「录出来的动图不动」最常见的原因。
    /// </summary>
    static void WriteGifHeader(Stream s, int w, int h)
    {
        s.Write("GIF89a"u8);
        Le16(s, w);
        Le16(s, h);
        s.WriteByte(0x00);   // 无全局调色板
        s.WriteByte(0x00);   // 背景色索引
        s.WriteByte(0x00);   // 像素宽高比

        s.Write([0x21, 0xFF, 0x0B]);
        s.Write("NETSCAPE2.0"u8);
        s.Write([0x03, 0x01]);
        Le16(s, 0);          // 0 = 无限循环
        s.WriteByte(0x00);
    }

    static void WriteGifFrame(Stream s, GifFrameParts f, int delayCentis, int left, int top)
    {
        // 保留上一帧画布（Disposal=1），仅覆盖变化像素；增量帧启用透明色（0x05）跳过静止区域。
        var hasTransparent = f.TransparentIndex >= 0;
        s.Write([0x21, 0xF9, 0x04, (byte)(hasTransparent ? 0x05 : 0x04)]);
        Le16(s, delayCentis);
        s.WriteByte(hasTransparent ? (byte)f.TransparentIndex : (byte)0x00);
        s.WriteByte(0x00);

        s.WriteByte(0x2C);
        Le16(s, left);
        Le16(s, top);
        Le16(s, f.Width);
        Le16(s, f.Height);
        s.WriteByte((byte)(0x80 | (f.Interlaced ? 0x40 : 0x00) | ((f.PaletteBits - 1) & 0x07)));
        s.Write(f.Palette);
        s.Write(f.Lzw);
    }

    static void Le16(Stream s, int v)
    {
        s.WriteByte((byte)(v & 0xFF));
        s.WriteByte((byte)((v >> 8) & 0xFF));
    }
}
