using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FlashTrans.Interop;

/// <summary>一块抓下来的屏幕像素。BGRA32，逐行紧密排列（Stride = Width * 4）。</summary>
public sealed class CapturedImage(int width, int height, byte[] pixels)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels;
    public int Stride => Width * 4;

    public BitmapSource ToBitmap()
    {
        var bmp = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, Pixels, Stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>存成 PNG。目录不存在会自己建。</summary>
    public void SavePng(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(ToBitmap()));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        enc.Save(fs);
    }

    /// <summary>
    /// 面向录制临时帧的轻量 24 位 RGB PNG 写入：跳过 WPF/WIC 整帧原生位图拷贝，
    /// 直接从 BGRA32 像素按 Sub 滤镜 + CompressionLevel.Fastest 流式写入标准 PNG。
    /// </summary>
    internal void SaveFastPng(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        fs.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], Height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 2;  // color type: Truecolor RGB（抓屏像素恒不透明）
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WritePngChunk(fs, PngChunkIhdr, ihdr);

        var rowBytes = checked(1 + Width * 3);
        var rowBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
        try
        {
            using (var idat = new PngIdatStream(fs))
            using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                var pixels = Pixels;
                var stride = Stride;
                var width = Width;
                for (var y = 0; y < Height; y++)
                {
                    var srcRow = y * stride;
                    rowBuf[0] = 1; // Sub 滤镜：纯色/界面录屏下压缩率高且计算极快
                    byte prevR = 0, prevG = 0, prevB = 0;
                    var dst = 1;
                    for (var x = 0; x < width; x++)
                    {
                        var src = srcRow + x * 4;
                        var b = pixels[src];
                        var g = pixels[src + 1];
                        var r = pixels[src + 2];
                        rowBuf[dst] = (byte)(r - prevR);
                        rowBuf[dst + 1] = (byte)(g - prevG);
                        rowBuf[dst + 2] = (byte)(b - prevB);
                        prevR = r;
                        prevG = g;
                        prevB = b;
                        dst += 3;
                    }
                    zlib.Write(rowBuf, 0, rowBytes);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBuf);
        }

        fs.Write(PngIendChunk);
    }

    static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    static ReadOnlySpan<byte> PngChunkIhdr => [(byte)'I', (byte)'H', (byte)'D', (byte)'R'];
    static ReadOnlySpan<byte> PngChunkIdat => [(byte)'I', (byte)'D', (byte)'A', (byte)'T'];
    static ReadOnlySpan<byte> PngIendChunk => [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
    static readonly uint[] Crc32Table = BuildCrc32Table();

    static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Crc32Table;
        foreach (var b in data) crc = table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    static void WritePngChunk(Stream target, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header[0..4], data.Length);
        type.CopyTo(header[4..8]);
        target.Write(header);
        if (!data.IsEmpty) target.Write(data);
        var crc = UpdateCrc32(UpdateCrc32(0xFFFFFFFFu, type), data) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        target.Write(crcBytes);
    }

    /// <summary>按 64KB 固定块边压缩边写出 IDAT，避免整帧压缩结果先攒进大 MemoryStream。</summary>
    sealed class PngIdatStream : Stream
    {
        const int ChunkCapacity = 65536;
        readonly Stream _target;
        readonly byte[] _buffer;
        int _count;
        bool _disposed;

        public PngIdatStream(Stream target)
        {
            _target = target;
            _buffer = ArrayPool<byte>.Shared.Rent(ChunkCapacity);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                var take = Math.Min(buffer.Length, ChunkCapacity - _count);
                buffer[..take].CopyTo(_buffer.AsSpan(_count, take));
                _count += take;
                buffer = buffer[take..];
                if (_count == ChunkCapacity) FlushChunk();
            }
        }

        public override void Flush() => FlushChunk();

        void FlushChunk()
        {
            if (_count == 0) return;
            WritePngChunk(_target, PngChunkIdat, _buffer.AsSpan(0, _count));
            _count = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;
            try { if (disposing) FlushChunk(); }
            finally
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>放大到至少这么高，给 OCR 用。小字号直接识别容易漏字。</summary>
    public CapturedImage ScaleUpTo(int minHeight, int maxScale = 4)
    {
        if (Height <= 0 || Height >= minHeight) return this;
        var factor = Math.Min(maxScale, (int)Math.Ceiling((double)minHeight / Height));
        if (factor <= 1) return this;

        var src = ToBitmap();
        var scaled = new TransformedBitmap(src, new ScaleTransform(factor, factor));
        var w = scaled.PixelWidth;
        var h = scaled.PixelHeight;
        var stride = w * 4;
        var buf = new byte[stride * h];
        scaled.CopyPixels(buf, stride, 0);
        return new CapturedImage(w, h, buf);
    }

    /// <summary>给 OCR 用的整数倍最近邻放大，避免细笔画被插值抹掉。</summary>
    public CapturedImage ScaleUpForOcr(int minHeight = 640, int maxScale = 8,
                                      int maxDimension = 4096)
    {
        if (Width <= 0 || Height <= 0) return this;
        var factor = Math.Min(maxScale, (int)Math.Ceiling((double)minHeight / Height));
        var longest = Math.Max(Width, Height);
        if (longest > 0) factor = Math.Min(factor, Math.Max(1, maxDimension / longest));
        if (factor <= 1) return this;

        var w = checked(Width * factor);
        var h = checked(Height * factor);
        var stride = w * 4;
        var buf = GC.AllocateUninitializedArray<byte>(stride * h);
        for (var y = 0; y < h; y++)
        {
            var srcRow = (y / factor) * Stride;
            var dstRow = y * stride;
            for (var x = 0; x < w; x++)
            {
                var src = srcRow + (x / factor) * 4;
                var dst = dstRow + x * 4;
                buf[dst] = Pixels[src];
                buf[dst + 1] = Pixels[src + 1];
                buf[dst + 2] = Pixels[src + 2];
                buf[dst + 3] = 0xFF;
            }
        }
        return new CapturedImage(w, h, buf);
    }

    /// <summary>给紧裁切文字加少量同背景留白，避免首尾笔画被当作图像边界丢弃。</summary>
    internal CapturedImage PadForOcr(int padding = 16, int maxDimension = 4096)
    {
        if (Width <= 0 || Height <= 0) return this;
        padding = Math.Min(padding, (maxDimension - Math.Max(Width, Height)) / 2);
        return padding <= 0 ? this : PadForOcrEdges(padding, padding, padding, padding, maxDimension);
    }

    /// <summary>按四边独立像素边距补齐同底色留白，方便精确对齐 32 像素倍数且避免二次缩放模糊。</summary>
    internal CapturedImage PadForOcrEdges(int padLeft, int padTop, int padRight, int padBottom, int maxDimension = 4096)
    {
        if (Width <= 0 || Height <= 0) return this;
        padLeft = Math.Max(0, padLeft);
        padRight = Math.Max(0, padRight);
        padTop = Math.Max(0, padTop);
        padBottom = Math.Max(0, padBottom);
        var maxExtraW = Math.Max(0, maxDimension - Width);
        var maxExtraH = Math.Max(0, maxDimension - Height);
        if (padLeft + padRight > maxExtraW)
        {
            padLeft = maxExtraW / 2;
            padRight = maxExtraW - padLeft;
        }
        if (padTop + padBottom > maxExtraH)
        {
            padTop = maxExtraH / 2;
            padBottom = maxExtraH - padTop;
        }
        if (padLeft == 0 && padRight == 0 && padTop == 0 && padBottom == 0) return this;

        // 用边缘像素的亮度中位数估计背景，深色截图也不会被强行补成白边。
        var edges = new List<int>();
        var step = Math.Max(1, Math.Min(Width, Height) / 16);
        void Add(int x, int y)
        {
            var i = y * Stride + x * 4;
            edges.Add(Pixels[i] | Pixels[i + 1] << 8 | Pixels[i + 2] << 16);
        }
        for (var x = 0; x < Width; x += step) { Add(x, 0); Add(x, Height - 1); }
        for (var y = 0; y < Height; y += step) { Add(0, y); Add(Width - 1, y); }
        var color = edges.OrderBy(c => Luma((byte)c, (byte)(c >> 8), (byte)(c >> 16)))
            .ElementAt(edges.Count / 2);
        var w = checked(Width + padLeft + padRight);
        var h = checked(Height + padTop + padBottom);
        var pixels = GC.AllocateUninitializedArray<byte>(checked(w * h * 4));
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)color;
            pixels[i + 1] = (byte)(color >> 8);
            pixels[i + 2] = (byte)(color >> 16);
            pixels[i + 3] = 255;
        }
        for (var y = 0; y < Height; y++)
            Buffer.BlockCopy(Pixels, y * Stride, pixels, ((y + padTop) * w + padLeft) * 4, Stride);
        return new CapturedImage(w, h, pixels);
    }

    /// <summary>快速检测图像是否存在可辨识的前景对比度；纯色空白图可跳过后续小图补检，避免无谓耗时和误识别。</summary>
    internal bool HasVisibleContent()
    {
        if (Width <= 0 || Height <= 0 || Pixels.Length < 4) return false;
        var stepX = Width * Height <= 8192 ? 1 : Math.Max(1, Width / 64);
        var stepY = Width * Height <= 8192 ? 1 : Math.Max(1, Height / 64);
        int minL = 255, maxL = 0;
        int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
        for (var y = 0; y < Height; y += stepY)
        {
            var row = y * Stride;
            for (var x = 0; x < Width; x += stepX)
            {
                var i = row + x * 4;
                var b = Pixels[i];
                var g = Pixels[i + 1];
                var r = Pixels[i + 2];
                var l = (r * 77 + g * 150 + b * 29) >> 8;
                if (l < minL) minL = l;
                if (l > maxL) maxL = l;
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                if (g < minG) minG = g;
                if (g > maxG) maxG = g;
                if (b < minB) minB = b;
                if (b > maxB) maxB = b;
                if (maxL - minL >= 14 || (maxR - minR) + (maxG - minG) + (maxB - minB) >= 36)
                    return true;
            }
        }
        return false;
    }

    /// <summary>保留抗锯齿的补充通道；每一步都受 Windows OCR 最大边长约束。</summary>
    internal CapturedImage SmoothForOcr(int maxDimension = 4096)
    {
        if (Width <= 0 || Height <= 0) return this;
        var scale = Math.Min(4, maxDimension / Math.Max(Width, Height));
        return ScaleUpTo(320, scale).PadForOcr(16, maxDimension)
            .ScaleUpForOcr(640, 8, maxDimension);
    }

    /// <summary>按 90 度转动像素，不做插值，也不改原截图。</summary>
    internal CapturedImage RotateForOcr(bool clockwise)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(Pixels.Length);
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                var source = y * Stride + x * 4;
                var dx = clockwise ? Height - y - 1 : y;
                var dy = clockwise ? x : Width - x - 1;
                var dest = (dy * Height + dx) * 4;
                pixels[dest] = Pixels[source];
                pixels[dest + 1] = Pixels[source + 1];
                pixels[dest + 2] = Pixels[source + 2];
                pixels[dest + 3] = Pixels[source + 3];
            }
        return new CapturedImage(Height, Width, pixels);
    }

    /// <summary>生成适合 OCR 的灰度高对比版本。</summary>
    public CapturedImage EnhanceForOcr()
    {
        if (Width <= 0 || Height <= 0 || Pixels.Length == 0) return this;
        byte min = 255, max = 0;
        for (var i = 0; i + 3 < Pixels.Length; i += 4)
        {
            var gray = Luma(Pixels[i], Pixels[i + 1], Pixels[i + 2]);
            if (gray < min) min = gray;
            if (gray > max) max = gray;
        }
        var range = max - min;
        var buf = GC.AllocateUninitializedArray<byte>(Pixels.Length);
        for (var i = 0; i + 3 < Pixels.Length; i += 4)
        {
            var gray = Luma(Pixels[i], Pixels[i + 1], Pixels[i + 2]);
            var v = range >= 32 ? (gray - min) * 255 / range : gray;
            var b = (byte)Math.Clamp(v, 0, 255);
            buf[i] = b;
            buf[i + 1] = b;
            buf[i + 2] = b;
            buf[i + 3] = 0xFF;
        }
        return new CapturedImage(Width, Height, buf);
    }

    /// <summary>把图像转成 Otsu 黑白图，补救低对比度的括号、冒号和下划线。</summary>
    public CapturedImage BinarizeForOcr()
    {
        if (Width <= 0 || Height <= 0 || Pixels.Length == 0) return this;
        var histogram = new int[256];
        for (var i = 0; i + 3 < Pixels.Length; i += 4)
            histogram[Luma(Pixels[i], Pixels[i + 1], Pixels[i + 2])]++;

        var total = Width * Height;
        long weighted = 0;
        for (var i = 0; i < histogram.Length; i++) weighted += (long)i * histogram[i];
        long weight = 0, sum = 0;
        var best = -1.0;
        var threshold = 127;
        for (var i = 0; i < histogram.Length; i++)
        {
            weight += histogram[i];
            if (weight == 0) continue;
            var other = total - weight;
            if (other == 0) break;
            sum += (long)i * histogram[i];
            var meanA = (double)sum / weight;
            var meanB = (double)(weighted - sum) / other;
            var variance = (double)weight * other * (meanA - meanB) * (meanA - meanB);
            if (variance > best) { best = variance; threshold = i; }
        }

        var buf = GC.AllocateUninitializedArray<byte>(Pixels.Length);
        for (var i = 0; i + 3 < Pixels.Length; i += 4)
        {
            var value = Luma(Pixels[i], Pixels[i + 1], Pixels[i + 2]) <= threshold ? (byte)0 : (byte)255;
            buf[i] = value;
            buf[i + 1] = value;
            buf[i + 2] = value;
            buf[i + 3] = 0xFF;
        }
        return new CapturedImage(Width, Height, buf);
    }

    static byte Luma(byte b, byte g, byte r) =>
        (byte)((19 * b + 183 * g + 54 * r + 128) >> 8);

    /// <summary>
    /// 打上马赛克：每 block×block 个像素取平均，整块涂成那个平均色。
    ///
    /// 自己算而不是「缩小再放大」——缩放这条路要过 WPF 两道重采样，
    /// 想让它出硬边得处处挂对 NearestNeighbor，漏一处就糊成一片。
    /// 马赛克是用来遮东西的，糊而不碎意味着字还认得出来，那就等于没遮。
    /// </summary>
    public CapturedImage Mosaic(int block)
    {
        return MosaicRegion(0, 0, Width, Height, block);
    }

    /// <summary>
    /// 只对目标子区域按整图网格对齐计算马赛克，避免在小选区上为整张 4K 虚拟桌面分配并计算马赛克位图。
    /// </summary>
    internal CapturedImage MosaicRegion(int rx, int ry, int rw, int rh, int block)
    {
        block = Math.Max(2, block);
        rx = Math.Clamp(rx, 0, Width);
        ry = Math.Clamp(ry, 0, Height);
        rw = Math.Clamp(rw, 0, Width - rx);
        rh = Math.Clamp(rh, 0, Height - ry);
        if (rw <= 0 || rh <= 0) return new CapturedImage(0, 0, []);

        var outStride = checked(rw * 4);
        var outBuf = GC.AllocateUninitializedArray<byte>(checked(outStride * rh));
        var srcPixels = Pixels;
        var srcStride = Stride;
        var endX = rx + rw;
        var endY = ry + rh;

        // 按整图 (0, 0) 的 block 网格对齐起点，确保局部马赛克与整图马赛克逐像素一致。
        var startBy = (ry / block) * block;
        var startBx = (rx / block) * block;
        for (var by = startBy; by < endY; by += block)
        {
            var yEnd = Math.Min(by + block, Height);
            var fillY0 = Math.Max(by, ry);
            var fillY1 = Math.Min(yEnd, endY);
            for (var bx = startBx; bx < endX; bx += block)
            {
                var xEnd = Math.Min(bx + block, Width);
                var fillX0 = Math.Max(bx, rx);
                var fillX1 = Math.Min(xEnd, endX);

                // 一块里所有像素加起来求平均。用 long 装：一块最大 40×40，
                // 单通道最多 1600×255，int 也够，但求和累加习惯上留出余量。
                long b = 0, g = 0, r = 0, a = 0;
                for (var y = by; y < yEnd; y++)
                {
                    var row = y * srcStride;
                    for (var x = bx; x < xEnd; x++)
                    {
                        var i = row + x * 4;
                        b += srcPixels[i];
                        g += srcPixels[i + 1];
                        r += srcPixels[i + 2];
                        a += srcPixels[i + 3];
                    }
                }

                var n = (xEnd - bx) * (yEnd - by);
                var cb = (byte)(b / n);
                var cg = (byte)(g / n);
                var cr = (byte)(r / n);
                var ca = (byte)(a / n);

                for (var y = fillY0; y < fillY1; y++)
                {
                    var row = (y - ry) * outStride;
                    for (var x = fillX0; x < fillX1; x++)
                    {
                        var i = row + (x - rx) * 4;
                        outBuf[i] = cb;
                        outBuf[i + 1] = cg;
                        outBuf[i + 2] = cr;
                        outBuf[i + 3] = ca;
                    }
                }
            }
        }

        return new CapturedImage(rw, rh, outBuf);
    }
}

/// <summary>一组可复用的 GDI 抓屏资源。适合连续录制同一块固定区域。</summary>
public sealed class ScreenCaptureSession : IDisposable
{
    readonly int _x;
    readonly int _y;
    readonly int _width;
    readonly int _height;
    readonly IntPtr _screen;
    readonly IntPtr _memory;
    readonly IntPtr _dib;
    readonly IntPtr _bits;
    readonly IntPtr _old;
    bool _disposed;

    ScreenCaptureSession(int x, int y, int width, int height,
                         IntPtr screen, IntPtr memory, IntPtr dib,
                         IntPtr bits, IntPtr old)
    {
        _x = x;
        _y = y;
        _width = width;
        _height = height;
        _screen = screen;
        _memory = memory;
        _dib = dib;
        _bits = bits;
        _old = old;
    }

    public static ScreenCaptureSession? Open(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;

        var screen = Win32.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;

        var memory = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var old = IntPtr.Zero;
        var opened = false;
        try
        {
            memory = Win32.CreateCompatibleDC(screen);
            if (memory == IntPtr.Zero) return null;

            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Win32.BI_RGB,
                }
            };
            dib = Win32.CreateDIBSection(screen, ref info, Win32.DIB_RGB_COLORS,
                                         out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;

            old = Win32.SelectObject(memory, dib);
            if (old == IntPtr.Zero) return null;

            var session = new ScreenCaptureSession(x, y, width, height,
                                                   screen, memory, dib, bits, old);
            opened = true;
            return session;
        }
        finally
        {
            if (!opened && memory != IntPtr.Zero)
            {
                if (old != IntPtr.Zero) Win32.SelectObject(memory, old);
                if (dib != IntPtr.Zero) Win32.DeleteObject(dib);
                Win32.DeleteDC(memory);
            }
            if (!opened) Win32.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public unsafe CapturedImage? Grab(CapturedImage? previous = null, Func<int, byte[]>? allocateBuffer = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ScreenCaptureSession));
        if (!Win32.BitBlt(_memory, 0, 0, _width, _height, _screen, _x, _y,
                          Win32.SRCCOPY | Win32.CAPTUREBLT))
            return null;

        Win32.GdiFlush();
        var pixelCount = _width * _height;
        if (previous is not null && previous.Width == _width && previous.Height == _height)
        {
            // GDI 的 alpha 未定义，只比较 RGB；静止画面复用不可变快照，减少整屏数组分配。
            var current = new ReadOnlySpan<uint>((void*)_bits, pixelCount);
            var old = MemoryMarshal.Cast<byte, uint>(previous.Pixels);
            if (RgbEqual(current, old)) return previous;
        }
        var byteCount = pixelCount * 4;
        var buf = allocateBuffer is not null ? allocateBuffer(byteCount) : GC.AllocateUninitializedArray<byte>(byteCount);
        CopyAndForceOpaque((uint*)_bits, buf, pixelCount);
        return new CapturedImage(_width, _height, buf);
    }

    static bool RgbEqual(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b)
    {
        var i = 0;
        if (System.Numerics.Vector.IsHardwareAccelerated && a.Length >= Vector<uint>.Count)
        {
            var mask = new Vector<uint>(0x00FFFFFFu);
            var vecA = MemoryMarshal.Cast<uint, Vector<uint>>(a);
            var vecB = MemoryMarshal.Cast<uint, Vector<uint>>(b);
            for (var v = 0; v < vecA.Length; v++)
                if (((vecA[v] ^ vecB[v]) & mask) != Vector<uint>.Zero) return false;
            i = vecA.Length * Vector<uint>.Count;
        }
        for (; i < a.Length; i++)
            if (((a[i] ^ b[i]) & 0x00FFFFFFu) != 0) return false;
        return true;
    }

    static unsafe void CopyAndForceOpaque(uint* src, byte[] dstBytes, int pixelCount)
    {
        fixed (byte* dstPtr = dstBytes)
        {
            var dst = (uint*)dstPtr;
            var i = 0;
            if (System.Numerics.Vector.IsHardwareAccelerated && pixelCount >= Vector<uint>.Count)
            {
                var alpha = new Vector<uint>(0xFF000000u);
                var count = Vector<uint>.Count;
                var limit = pixelCount - count;
                for (; i <= limit; i += count)
                {
                    var v = *(Vector<uint>*)(src + i);
                    *(Vector<uint>*)(dst + i) = v | alpha;
                }
            }
            for (; i < pixelCount; i++) dst[i] = src[i] | 0xFF000000u;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_old != IntPtr.Zero) Win32.SelectObject(_memory, _old);
        if (_dib != IntPtr.Zero) Win32.DeleteObject(_dib);
        if (_memory != IntPtr.Zero) Win32.DeleteDC(_memory);
        if (_screen != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, _screen);
    }
}

/// <summary>用 GDI 抓屏。坐标是物理像素（本程序声明了 per-monitor v2，不会被系统虚拟化）。</summary>
public static class ScreenCapture
{
    /// <summary>整个虚拟桌面的物理像素范围，多显示器时含负坐标。</summary>
    public static RECT VirtualScreen()
    {
        var x = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
        var y = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
        return new RECT
        {
            Left = x,
            Top = y,
            Right = x + Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN),
            Bottom = y + Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN),
        };
    }

    /// <summary>抓一块屏幕。失败或宽高为 0 时返回 null。</summary>
    public static CapturedImage? Grab(int x, int y, int width, int height)
    {
        using var session = ScreenCaptureSession.Open(x, y, width, height);
        return session?.Grab();
    }

    public static CapturedImage? Grab(RECT r) => Grab(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    /// <summary>WPF 单位的矩形换成物理像素。选区窗口给出的是 DIP。</summary>
    public static RECT ToPixels(Rect dip, double scaleX, double scaleY) => new()
    {
        Left = (int)Math.Round(dip.Left * scaleX),
        Top = (int)Math.Round(dip.Top * scaleY),
        Right = (int)Math.Round(dip.Right * scaleX),
        Bottom = (int)Math.Round(dip.Bottom * scaleY),
    };
}
