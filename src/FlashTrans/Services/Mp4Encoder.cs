using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FlashTrans.Core;
using FlashTrans.Interop;
using Mf = FlashTrans.Interop.MediaFoundation;

namespace FlashTrans.Services;

/// <summary>逐帧喂给系统 Media Foundation，以 H.264 编码；可在同一 MP4 中写入 AAC 音轨。</summary>
public static class Mp4Encoder
{
    static readonly string EncoderDll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mfh264enc.dll");

    /// <summary>只用于界面提示，实际可用性仍由编码器初始化决定。</summary>
    public static bool Available { get { try { return File.Exists(EncoderDll); } catch { return false; } } }

    /// <summary>沿用已验证的 4 像素对齐；系统 H.264 的边长只为偶数时也曾转码失败。</summary>
    internal static int Align4(int value) => value - (value & 3);
    internal static double BitsPerPixel = 0.12;
    internal static uint? ForceBitrate;
    internal static uint Bitrate(int w, int h, int fps) =>
        (uint)Math.Clamp((long)((double)w * h * fps * BitsPerPixel), 800_000, 40_000_000);

    /// <summary>保留容器后缀供系统选择 MP4 sink；编码成功前不改最终文件。</summary>
    internal static string SidecarPath(string finalPath)
    {
        var directory = Path.GetDirectoryName(finalPath) ?? "";
        var extension = Path.GetExtension(finalPath);
        if (string.IsNullOrEmpty(extension)) extension = ".mp4";
        return Path.Combine(directory, Path.GetFileNameWithoutExtension(finalPath) + ".part" + extension);
    }

    public static Task<AnimResult> SaveAsync(IReadOnlyList<string> frames, string outPath, int fps,
        string? audioPath = null, CancellationToken ct = default)
    {
        if (frames.Count == 0) throw new InvalidOperationException("没有帧可以编码。");
        ct.ThrowIfCancellationRequested();
        return Task.Run(() => Save(frames, outPath, Math.Max(1, fps), audioPath, ct), ct);
    }

    static AnimResult Save(IReadOnlyList<string> frames, string outPath, int fps, string? audioPath, CancellationToken ct)
    {
        using var apartment = new NativeWinRt.Apartment();
        using var foundation = new Mf.Lifetime();
        var finalPath = Path.GetFullPath(outPath);
        var temporary = SidecarPath(finalPath);
        try
        {
            ct.ThrowIfCancellationRequested();
            var first = AnimEncoder.LoadFrame(frames[0]);
            var width = Align4(first.PixelWidth);
            var height = Align4(first.PixelHeight);
            if (width < 4 || height < 4) throw new InvalidOperationException($"区域太小，编不了 MP4（{width}×{height}）。");
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            if (!string.IsNullOrEmpty(audioPath) && File.Exists(audioPath))
            {
                try
                {
                    using var audio = new PcmWave(audioPath);
                    Encode(frames, temporary, width, height, fps, audio, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    Log.Warn("音视频合成失败，保存纯视频文件：" + ex.Message);
                    File.Delete(temporary);
                    Encode(frames, temporary, width, height, fps, null, ct);
                }
            }
            else Encode(frames, temporary, width, height, fps, null, ct);
            ct.ThrowIfCancellationRequested();
            var bytes = new FileInfo(temporary).Length;
            if (bytes == 0) throw new InvalidOperationException("转码跑完了但文件是空的。");
            File.Move(temporary, finalPath, overwrite: true);
            return new AnimResult(finalPath, RecordFormat.Mp4, bytes);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception ex) { Log.Warn("清理 MP4 临时文件失败：" + ex.Message); }
            throw;
        }
    }

    static void Encode(IReadOnlyList<string> frames, string path, int width, int height, int fps,
        PcmWave? audio, CancellationToken ct)
    {
        try
        {
            EncodeCore(frames, path, width, height, fps, audio, ct, useNv12FastPath: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            ct.ThrowIfCancellationRequested();
            // 极少数老旧显卡驱动/MFT 可能拒绝 High Profile、CABAC 或 NV12 输入；自动回退到兼容 RGB32 路径。
            Log.Warn("MP4 NV12/High 编码路径失败，回退至兼容 RGB32 路径：" + ex.Message);
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            EncodeCore(frames, path, width, height, fps, audio, ct, useNv12FastPath: false);
        }
    }

    static void EncodeCore(IReadOnlyList<string> frames, string path, int width, int height, int fps,
        PcmWave? audio, CancellationToken ct, bool useNv12FastPath)
    {
        ct.ThrowIfCancellationRequested();
        using var writer = Mf.SinkWriter(path);
        ct.ThrowIfCancellationRequested();
        using var videoOutput = VideoType(Mf.H264, width, height, fps);
        Mf.Set(videoOutput, Mf.AverageBitrate, ForceBitrate ?? Bitrate(width, height, fps));
        if (useNv12FastPath)
        {
            // High Profile（100）启用 8x8 变换与 CABAC，在几乎不影响画质前提下减小 H.264 体积。
            Mf.Set(videoOutput, Mf.Mpeg2Profile, 100u);
            Mf.Set(videoOutput, Mf.YuvMatrix, 2u);         // MFVideoTransferMatrix_BT601
            Mf.Set(videoOutput, Mf.VideoNominalRange, 2u); // MFNominalRange_16_235
        }
        var videoStream = Mf.AddStream(writer, videoOutput);
        // 优先直接喂 NV12（顶行优先，1.5 B/px）跳过系统软件色度转换 DMO 与整屏翻行拷贝；回退路径用 RGB32。
        using var videoInput = VideoType(useNv12FastPath ? Mf.Nv12 : Mf.Rgb32, width, height, fps);
        Mf.Set(videoInput, Mf.DefaultStride, (uint)(useNv12FastPath ? width : width * 4));
        if (useNv12FastPath)
        {
            Mf.Set(videoInput, Mf.YuvMatrix, 2u);
            Mf.Set(videoInput, Mf.VideoNominalRange, 2u);
        }
        using var encodingParameters = Mf.Attributes();
        if (ForceBitrate is null)
        {
            // 质量 VBR 让静止/局部变化少占空间，长 GOP + CABAC 进一步压低码率而不损画质。
            Mf.Set(encodingParameters, new Guid("1c0608e9-370c-4710-8a58-cb6181c42423"), 3u); // AVEncCommonRateControlMode_Quality
            Mf.Set(encodingParameters, new Guid("fcbf57a3-7ea5-4b0c-9644-69b40c39c391"), useNv12FastPath ? 80u : 85u); // AVEncCommonQuality
            if (useNv12FastPath)
            {
                Mf.Set(encodingParameters, new Guid("ee6cad62-d305-4248-a50e-e1b255f7caf8"), 1u); // AVEncH264CABACEnable
                Mf.Set(encodingParameters, new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1"), (uint)Math.Clamp(fps * 3, 24, 180)); // AVEncMPVGOPSize
                Mf.Set(encodingParameters, new Guid("98332df8-03cd-476b-89fa-3f9e442dec9f"), 33u); // AVEncCommonQualityVsSpeed
            }
        }
        ct.ThrowIfCancellationRequested();
        Mf.SetInput(writer, videoStream, videoInput, encodingParameters);
        ct.ThrowIfCancellationRequested();
        uint audioStream = 0;
        if (audio is not null)
        {
            using var audioOutput = Mf.MediaType();
            Mf.Set(audioOutput, Mf.MajorType, Mf.Audio);
            Mf.Set(audioOutput, Mf.Subtype, Mf.Aac);
            // Windows AAC 支持 32/44.1/48kHz；其他 PCM 采样率由 sink 的转换器重采样。
            var outputRate = audio.SampleRate is 32000 or 44100 or 48000 ? audio.SampleRate : 48000u;
            Mf.Set(audioOutput, Mf.SampleRate, outputRate);
            Mf.Set(audioOutput, Mf.Channels, Math.Min(audio.Channels, 2u));
            Mf.Set(audioOutput, Mf.BitsPerSample, 16u);
            Mf.Set(audioOutput, Mf.AudioBytesPerSecond, 20_000u);
            Mf.Set(audioOutput, new Guid("bfbabe79-7434-4d1c-94f0-72a3b9e17188"), 0u);
            Mf.Set(audioOutput, new Guid("7632f0e6-9538-4d61-acda-ea29c8c14456"), 0x29u);
            audioStream = Mf.AddStream(writer, audioOutput);
            using var audioInput = Mf.MediaType();
            Mf.Set(audioInput, Mf.MajorType, Mf.Audio);
            Mf.Set(audioInput, Mf.Subtype, Mf.Pcm);
            Mf.Set(audioInput, Mf.SampleRate, audio.SampleRate);
            Mf.Set(audioInput, Mf.Channels, audio.Channels);
            Mf.Set(audioInput, Mf.BitsPerSample, 16u);
            Mf.Set(audioInput, Mf.BlockAlignment, audio.Channels * 2);
            Mf.Set(audioInput, Mf.AudioBytesPerSecond, checked(audio.SampleRate * audio.Channels * 2));
            Mf.SetInput(writer, audioStream, audioInput);
        }
        ct.ThrowIfCancellationRequested();
        Mf.Begin(writer);
        var totalTime = frames.Count * 10_000_000L / fps;
        long audioFrames = 0;
        var prefetch = AnimEncoder.GifEncodingParallelism(width, height);
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new Queue<Task<PooledFrame>>();
        string? queuedPath = null;
        Task<PooledFrame>? queuedTask = null;
        var next = 0;

        Task<PooledFrame>? cachedTask = null;
        NativeCom? cachedBuffer = null;

        try
        {
            for (var frame = 0; frame < frames.Count; frame++)
            {
                ct.ThrowIfCancellationRequested();
                // 后台并发预解 PNG + 转 NV12；连续复用路径共享同一任务，不重复解码与分配。
                while (next < frames.Count && pending.Count < prefetch)
                {
                    var framePath = frames[next++];
                    if (framePath != queuedPath || queuedTask is null)
                    {
                        var pathCopy = framePath;
                        queuedTask = Task.Run(() => useNv12FastPath
                            ? FrameNv12(pathCopy, width, height, workers.Token)
                            : FrameRgb32(pathCopy, width, height, workers.Token), workers.Token);
                        queuedPath = framePath;
                    }
                    pending.Enqueue(queuedTask);
                }

                var time = frame * 10_000_000L / fps;
                var nextTime = (frame + 1L) * 10_000_000L / fps;
                var task = pending.Dequeue();
                var frameData = task.GetAwaiter().GetResult();
                // 连续静止帧复用同一只读 IMFMediaBuffer（COM 引用计数保活），避免重复分配和整屏拷贝。
                if (!ReferenceEquals(task, cachedTask) || cachedBuffer is null)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        cachedBuffer?.Dispose();
                        cachedBuffer = null;
                        cachedBuffer = Mf.CreateBuffer(frameData.Buffer, frameData.Length);
                        cachedTask = task;
                    }
                    finally
                    {
                        // Mf.CreateBuffer 已将数据拷贝进原生 IMFMediaBuffer，托管缓冲可立即归还池中。
                        frameData.Dispose();
                    }
                }
                else ct.ThrowIfCancellationRequested();
                Mf.WriteBuffer(writer, videoStream, cachedBuffer, time, nextTime - time);
                if (audio is null) continue;
                var maximumFrames = Math.Min(audio.TotalFrames, totalTime * audio.SampleRate / 10_000_000);
                while (audioFrames < maximumFrames && audioFrames * 10_000_000L / audio.SampleRate < nextTime)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(1024, maximumFrames - audioFrames);
                    var (bytes, length) = audio.ReadFrames(count);
                    var audioTime = audioFrames * 10_000_000L / audio.SampleRate;
                    audioFrames += count;
                    var duration = audioFrames * 10_000_000L / audio.SampleRate - audioTime;
                    Mf.Write(writer, audioStream, bytes, length, audioTime, duration);
                }
            }
            ct.ThrowIfCancellationRequested();
            Mf.Finish(writer);
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            cachedBuffer?.Dispose();
            workers.Cancel();
            try { Task.WhenAll(pending).GetAwaiter().GetResult(); }
            catch { /* 保留主流程异常。 */ }
            while (pending.Count > 0)
            {
                var task = pending.Dequeue();
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
            }
            if (queuedTask is { IsCompletedSuccessfully: true }) queuedTask.Result.Dispose();
        }
    }

    sealed class PooledFrame(byte[] buffer, int length) : IDisposable
    {
        int _disposed;
        public byte[] Buffer { get; } = buffer;
        public int Length { get; } = length;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ArrayPool<byte>.Shared.Return(Buffer);
        }
    }

    static NativeCom VideoType(Guid subtype, int width, int height, int fps)
    {
        var type = Mf.MediaType();
        try
        {
            Mf.Set(type, Mf.MajorType, Mf.Video);
            Mf.Set(type, Mf.Subtype, subtype);
            Mf.Set(type, Mf.FrameSize, Mf.Pair((uint)width, (uint)height));
            Mf.Set(type, Mf.FrameRate, Mf.Pair((uint)fps, 1));
            Mf.Set(type, Mf.PixelAspectRatio, Mf.Pair(1, 1));
            Mf.Set(type, Mf.InterlaceMode, 2u);
            return type;
        }
        catch { type.Dispose(); throw; }
    }

    static PooledFrame FrameNv12(string path, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = AnimEncoder.LoadFrame(path);
        var format = source.Format;
        var nv12Len = checked(width * height + (width * height) / 2);
        var nv12 = ArrayPool<byte>.Shared.Rent(nv12Len);
        try
        {
            if (format == PixelFormats.Rgb24 || format == PixelFormats.Bgr24)
            {
                // 临时帧本身是 24 位 RGB PNG：直接转 NV12，跳过 FormatConvertedBitmap 与 32 位扩充拷贝。
                var stride24 = checked(width * 3);
                var bytes = ArrayPool<byte>.Shared.Rent(checked(stride24 * height));
                try
                {
                    source.CopyPixels(new System.Windows.Int32Rect(0, 0, width, height), bytes, stride24, 0);
                    ct.ThrowIfCancellationRequested();
                    Convert24ToNv12(bytes, nv12, width, height, isRgb: format == PixelFormats.Rgb24);
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
            else
            {
                BitmapSource bgra = format == PixelFormats.Bgra32
                    ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                var stride = checked(width * 4);
                var bytes = ArrayPool<byte>.Shared.Rent(checked(stride * height));
                try
                {
                    bgra.CopyPixels(new System.Windows.Int32Rect(0, 0, width, height), bytes, stride, 0);
                    ct.ThrowIfCancellationRequested();
                    ConvertBgraToNv12(bytes, nv12, width, height);
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
            return new PooledFrame(nv12, nv12Len);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(nv12);
            throw;
        }
    }

    static PooledFrame FrameRgb32(string path, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = AnimEncoder.LoadFrame(path);
        BitmapSource bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = checked(width * 4);
        var length = checked(stride * height);
        var bytes = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            bgra.CopyPixels(new System.Windows.Int32Rect(0, 0, width, height), bytes, stride, 0);
            // RGB32 输入遵循 DIB bottom-up 布局。
            FlipRows(bytes, stride, height);
            ct.ThrowIfCancellationRequested();
            return new PooledFrame(bytes, length);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(bytes);
            throw;
        }
    }

    /// <summary>BGRA32 顶行优先转 NV12（BT.601 有限范围 16..235 / 16..240，2×2 色度平均）。</summary>
    static unsafe void ConvertBgraToNv12(byte[] bgra, byte[] nv12, int width, int height)
    {
        var ySize = checked(width * height);
        var stride = width * 4;

        fixed (byte* srcBase = bgra)
        fixed (byte* dstBase = nv12)
        {
            var uvBase = dstBase + ySize;
            for (var y = 0; y < height; y += 2)
            {
                var p0 = srcBase + (long)y * stride;
                var p1 = p0 + stride;
                var y0 = dstBase + (long)y * width;
                var y1 = y0 + width;
                var uv = uvBase + (long)(y >> 1) * width;

                for (var x = 0; x < width; x += 2, p0 += 8, p1 += 8)
                {
                    int b00 = p0[0], g00 = p0[1], r00 = p0[2];
                    int b01 = p0[4], g01 = p0[5], r01 = p0[6];
                    int b10 = p1[0], g10 = p1[1], r10 = p1[2];
                    int b11 = p1[4], g11 = p1[5], r11 = p1[6];

                    y0[x] = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
                    y0[x + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
                    y1[x] = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
                    y1[x + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

                    var r = (r00 + r01 + r10 + r11 + 2) >> 2;
                    var g = (g00 + g01 + g10 + g11 + 2) >> 2;
                    var b = (b00 + b01 + b10 + b11 + 2) >> 2;

                    uv[x] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    uv[x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            }
        }
    }

    /// <summary>RGB24/BGR24 顶行优先直接转 NV12（BT.601 有限范围，2×2 色度平均）。</summary>
    static unsafe void Convert24ToNv12(byte[] src24, byte[] nv12, int width, int height, bool isRgb)
    {
        var ySize = checked(width * height);
        var stride = width * 3;
        var rOff = isRgb ? 0 : 2;
        var bOff = isRgb ? 2 : 0;

        fixed (byte* srcBase = src24)
        fixed (byte* dstBase = nv12)
        {
            var uvBase = dstBase + ySize;
            for (var y = 0; y < height; y += 2)
            {
                var p0 = srcBase + (long)y * stride;
                var p1 = p0 + stride;
                var y0 = dstBase + (long)y * width;
                var y1 = y0 + width;
                var uv = uvBase + (long)(y >> 1) * width;

                for (var x = 0; x < width; x += 2, p0 += 6, p1 += 6)
                {
                    int r00 = p0[rOff], g00 = p0[1], b00 = p0[bOff];
                    int r01 = p0[3 + rOff], g01 = p0[4], b01 = p0[3 + bOff];
                    int r10 = p1[rOff], g10 = p1[1], b10 = p1[bOff];
                    int r11 = p1[3 + rOff], g11 = p1[4], b11 = p1[3 + bOff];

                    y0[x] = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
                    y0[x + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
                    y1[x] = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
                    y1[x + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

                    var r = (r00 + r01 + r10 + r11 + 2) >> 2;
                    var g = (g00 + g01 + g10 + g11 + 2) >> 2;
                    var b = (b00 + b01 + b10 + b11 + 2) >> 2;

                    uv[x] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                    uv[x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                }
            }
        }
    }

    internal static void FlipRows(byte[] bytes, int stride, int h)
    {
        var row = ArrayPool<byte>.Shared.Rent(stride);
        try
        {
            for (var y = 0; y < h / 2; y++)
            {
                var top = y * stride;
                var bottom = (h - 1 - y) * stride;
                Buffer.BlockCopy(bytes, top, row, 0, stride);
                Buffer.BlockCopy(bytes, bottom, bytes, top, stride);
                Buffer.BlockCopy(row, 0, bytes, bottom, stride);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(row); }
    }

    /// <summary>流式读取 RIFF PCM，避免整段录音常驻；8/24/32 位整数 PCM 转为 AAC 接受的 16 位。</summary>
    sealed class PcmWave : IDisposable
    {
        readonly FileStream _stream;
        readonly int _bits;
        readonly int _alignment;
        byte[] _readBuffer = [];
        byte[] _convertBuffer = [];
        public uint Channels { get; }
        public uint SampleRate { get; }
        public long TotalFrames { get; }

        public PcmWave(string path)
        {
            _stream = File.OpenRead(path);
            try
            {
                using var reader = new BinaryReader(_stream, Encoding.ASCII, leaveOpen: true);
                if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new InvalidDataException("音频不是 RIFF WAV。");
                var riffEnd = Math.Min(_stream.Length, reader.ReadUInt32() + 8L);
                if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE") throw new InvalidDataException("音频不是 WAV。");
                byte[]? format = null;
                long dataOffset = 0;
                long dataLength = 0;
                while (_stream.Position + 8 <= riffEnd)
                {
                    var id = Encoding.ASCII.GetString(reader.ReadBytes(4));
                    var length = reader.ReadUInt32();
                    var start = _stream.Position;
                    if (length > riffEnd - start) throw new InvalidDataException("WAV 数据块超过文件范围。");
                    if (id == "fmt ")
                    {
                        if (length < 16 || length > 4096) throw new InvalidDataException("WAV 格式块无效。");
                        format = reader.ReadBytes((int)length);
                    }
                    else if (id == "data" && dataOffset == 0) { dataOffset = start; dataLength = length; }
                    _stream.Position = start + length + (length & 1);
                }
                if (format is null || dataOffset == 0) throw new InvalidDataException("WAV 缺少格式或音频数据。");
                var tag = BinaryPrimitives.ReadUInt16LittleEndian(format);
                if (tag == 0xfffe && format.Length >= 40)
                {
                    if (new Guid(format.AsSpan(24, 16)) != Mf.Pcm) throw new InvalidDataException("WAV 扩展格式不是整数 PCM。");
                    tag = 1;
                }
                if (tag != 1) throw new InvalidDataException("音频需要整数 PCM WAV。");
                Channels = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(2));
                SampleRate = BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(4));
                _alignment = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(12));
                _bits = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(14));
                if (Channels is 0 or > 8 || SampleRate is 0 or > 384000 || _bits is not (8 or 16 or 24 or 32)
                    || _alignment != Channels * (_bits / 8) || dataLength % _alignment != 0)
                    throw new InvalidDataException("PCM 音频参数或数据长度无效。");
                TotalFrames = dataLength / _alignment;
                if (TotalFrames == 0) throw new InvalidDataException("WAV 没有音频样本。");
                _stream.Position = dataOffset;
            }
            catch { _stream.Dispose(); throw; }
        }

        public (byte[] Buffer, int Length) ReadFrames(int frames)
        {
            var inputLen = checked(frames * _alignment);
            if (_readBuffer.Length < inputLen) _readBuffer = new byte[inputLen];
            _stream.ReadExactly(_readBuffer.AsSpan(0, inputLen));
            if (_bits == 16) return (_readBuffer, inputLen);
            var outputLen = checked(frames * (int)Channels * 2);
            if (_convertBuffer.Length < outputLen) _convertBuffer = new byte[outputLen];
            var sampleBytes = _bits / 8;
            for (var source = 0; source < inputLen; source += sampleBytes)
            {
                var destination = source / sampleBytes * 2;
                short sample = _bits switch
                {
                    8 => (short)((_readBuffer[source] - 128) << 8),
                    24 => BinaryPrimitives.ReadInt16LittleEndian(_readBuffer.AsSpan(source + 1)),
                    _ => (short)(BinaryPrimitives.ReadInt32LittleEndian(_readBuffer.AsSpan(source)) >> 16),
                };
                BinaryPrimitives.WriteInt16LittleEndian(_convertBuffer.AsSpan(destination), sample);
            }
            return (_convertBuffer, outputLen);
        }

        public void Dispose() => _stream.Dispose();
    }
}
