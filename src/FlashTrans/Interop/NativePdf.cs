using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FlashTrans.Interop;

/// <summary>
/// 零依赖原生 WinRT PDF 渲染器：直接经 ABI 调用系统自带 Windows.Data.Pdf.PdfDocument，
/// 将无文本层（扫描件）页面渲染为内存位图供本机 OCR 识别，不引入第三方渲染库或 SDK 投影。
/// </summary>
internal sealed unsafe class NativePdfDocument : IDisposable
{
    static readonly Guid IidRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");
    static readonly Guid IidBufferFactory = new("71af914d-c10f-484b-bc50-14bc623b3a27");
    static readonly Guid IidBufferByteAccess = new("905a0fef-bc53-11df-8c49-001e4fc686da");
    static readonly Guid IidPdfDocumentStatics = new("433a0b5f-c007-4788-90f2-08143d922599");
    static readonly Guid IidPdfPageRenderOptions = new("3c98056f-b7cf-4c29-9a04-52d90267f425");

    const float TargetDpiScale = 200f / 96f;
    const float MaxRenderDimension = 2600f;
    const uint StreamChunkBytes = 256 * 1024;

    readonly NativeCom _document;
    readonly NativeCom _sourceStream;
    bool _disposed;

    NativePdfDocument(NativeCom document, NativeCom sourceStream)
    {
        _document = document;
        _sourceStream = sourceStream;
        PageCount = document.GetUInt32(7);
    }

    internal uint PageCount { get; }

    internal static Task<NativePdfDocument> OpenAsync(byte[] pdfBytes, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        using var apartment = new NativeWinRt.Apartment();
        var stream = CreateMemoryStream(pdfBytes, ct);
        try
        {
            using var statics = NativeWinRt.Factory("Windows.Data.Pdf.PdfDocument", IidPdfDocumentStatics);
            nint pending = 0;
            // IPdfDocumentStatics.LoadFromStreamAsync 在槽 8
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)NativeWinRt.Slot(statics.Pointer, 8))(
                statics.Pointer, stream.Pointer, &pending));
            using var op = new NativeCom(pending);
            var doc = NativeAsync.Wait(op, typeof(IPdfDocumentCompletedHandler), ct);
            return new NativePdfDocument(doc, stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }, ct);

    internal Task<CapturedImage> RenderPageAsync(uint pageIndex0Based, CancellationToken ct) => Task.Run(() =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (pageIndex0Based >= PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex0Based), $"PDF 页码越界：{pageIndex0Based + 1}/{PageCount}");

        using var apartment = new NativeWinRt.Apartment();
        nint pagePtr = 0;
        // IPdfDocument.GetPage 在槽 6
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)NativeWinRt.Slot(_document.Pointer, 6))(
            _document.Pointer, pageIndex0Based, &pagePtr));
        using var page = new NativeCom(pagePtr, close: true);

        NativeSize pageSize = default;
        // IPdfPage.get_Size 在槽 10（单位为 96 DPI DIP）
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, NativeSize*, int>)NativeWinRt.Slot(page.Pointer, 10))(
            page.Pointer, &pageSize));
        var (destWidth, destHeight) = ComputeRenderSize(pageSize.Width, pageSize.Height);

        using var options = NativeWinRt.Activate("Windows.Data.Pdf.PdfPageRenderOptions", IidPdfPageRenderOptions);
        // put_DestinationWidth=9, put_DestinationHeight=11, put_BackgroundColor=13, put_IsIgnoringHighContrast=15
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)NativeWinRt.Slot(options.Pointer, 9))(options.Pointer, destWidth));
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)NativeWinRt.Slot(options.Pointer, 11))(options.Pointer, destHeight));
        var white = new NativeColor { A = 255, R = 255, G = 255, B = 255 };
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, NativeColor, int>)NativeWinRt.Slot(options.Pointer, 13))(options.Pointer, white));
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, byte, int>)NativeWinRt.Slot(options.Pointer, 15))(options.Pointer, 1));

        using var outputStream = NativeWinRt.Activate("Windows.Storage.Streams.InMemoryRandomAccessStream", IidRandomAccessStream);
        nint actionPtr = 0;
        // IPdfPage.RenderWithOptionsToStreamAsync 在槽 7
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)NativeWinRt.Slot(page.Pointer, 7))(
            page.Pointer, outputStream.Pointer, options.Pointer, &actionPtr));
        using var action = new NativeCom(actionPtr);
        NativeAsync.WaitAction(action, ct);

        var encodedBytes = ReadStreamBytes(outputStream, ct);
        return DecodeImage(encodedBytes);
    }, ct);

    internal static (uint Width, uint Height) ComputeRenderSize(float dipWidth, float dipHeight)
    {
        if (dipWidth <= 0 || dipHeight <= 0 || float.IsNaN(dipWidth) || float.IsNaN(dipHeight))
            return (1654, 2339); // 默认 A4 @ 200 DPI
        var longest = Math.Max(dipWidth, dipHeight);
        var scale = TargetDpiScale;
        if (longest * scale > MaxRenderDimension)
            scale = MaxRenderDimension / longest;
        else if (longest * scale < 1200f)
            scale = Math.Min(4.0f, 1200f / longest);
        var width = (uint)Math.Clamp(Math.Round(dipWidth * scale), 1, MaxRenderDimension);
        var height = (uint)Math.Clamp(Math.Round(dipHeight * scale), 1, MaxRenderDimension);
        return (width, height);
    }

    static NativeCom CreateMemoryStream(byte[] data, CancellationToken ct)
    {
        var stream = NativeWinRt.Activate("Windows.Storage.Streams.InMemoryRandomAccessStream", IidRandomAccessStream);
        try
        {
            nint outputPtr = 0;
            // IRandomAccessStream.GetOutputStreamAt 在槽 9
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint*, int>)NativeWinRt.Slot(stream.Pointer, 9))(
                stream.Pointer, 0, &outputPtr));
            using var output = new NativeCom(outputPtr, close: true);
            using var bufferFactory = NativeWinRt.Factory("Windows.Storage.Streams.Buffer", IidBufferFactory);
            var chunkCapacity = (uint)Math.Min(Math.Max(1, data.Length), StreamChunkBytes);
            nint bufferPtr = 0;
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)NativeWinRt.Slot(bufferFactory.Pointer, 6))(
                bufferFactory.Pointer, chunkCapacity, &bufferPtr));
            using var buffer = new NativeCom(bufferPtr);
            using var access = buffer.Query(IidBufferByteAccess);
            nint rawPtr = 0;
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)NativeWinRt.Slot(access.Pointer, 3))(
                access.Pointer, &rawPtr));

            var offset = 0;
            while (offset < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                var count = (int)Math.Min(chunkCapacity, (uint)(data.Length - offset));
                Marshal.Copy(data, offset, rawPtr, count);
                // IBuffer.put_Length 在槽 8
                NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)NativeWinRt.Slot(buffer.Pointer, 8))(
                    buffer.Pointer, (uint)count));
                nint writePtr = 0;
                // IOutputStream.WriteAsync 在槽 6
                NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)NativeWinRt.Slot(output.Pointer, 6))(
                    output.Pointer, buffer.Pointer, &writePtr));
                using var writeOp = new NativeCom(writePtr);
                var written = NativeAsync.WaitUInt32(writeOp, typeof(IWriteUInt32CompletedHandler), ct, withProgress: true);
                if (written != (uint)count)
                    throw new IOException("写入 WinRT 内存流长度不匹配。");
                offset += count;
            }
            // IRandomAccessStream.Seek 在槽 11
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, ulong, int>)NativeWinRt.Slot(stream.Pointer, 11))(
                stream.Pointer, 0));
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    static byte[] ReadStreamBytes(NativeCom stream, CancellationToken ct)
    {
        ulong size = 0;
        // IRandomAccessStream.get_Size 在槽 6
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, ulong*, int>)NativeWinRt.Slot(stream.Pointer, 6))(
            stream.Pointer, &size));
        if (size == 0 || size > 64UL * 1024 * 1024)
            throw new InvalidDataException("系统 PDF 渲染结果为空或超过大小限制。");

        nint inputPtr = 0;
        // IRandomAccessStream.GetInputStreamAt 在槽 8
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint*, int>)NativeWinRt.Slot(stream.Pointer, 8))(
            stream.Pointer, 0, &inputPtr));
        using var input = new NativeCom(inputPtr, close: true);
        using var bufferFactory = NativeWinRt.Factory("Windows.Storage.Streams.Buffer", IidBufferFactory);
        const uint chunkSize = 64 * 1024;
        nint bufferPtr = 0;
        NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)NativeWinRt.Slot(bufferFactory.Pointer, 6))(
            bufferFactory.Pointer, chunkSize, &bufferPtr));
        using var buffer = new NativeCom(bufferPtr);
        using var output = new MemoryStream(checked((int)size));
        var scratch = new byte[chunkSize];
        while ((ulong)output.Length < size)
        {
            ct.ThrowIfCancellationRequested();
            var requested = (uint)Math.Min(chunkSize, size - (ulong)output.Length);
            nint readPtr = 0;
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int, nint*, int>)NativeWinRt.Slot(input.Pointer, 6))(
                input.Pointer, buffer.Pointer, requested, 0, &readPtr));
            using var readOp = new NativeCom(readPtr);
            using var readBuffer = NativeAsync.Wait(readOp, typeof(IBufferCompletedHandler), ct, withProgress: true);
            var length = readBuffer.GetUInt32(7);
            if (length == 0 || length > requested)
                throw new EndOfStreamException("读取系统 PDF 渲染图像流长度不匹配。");
            using var access = readBuffer.Query(IidBufferByteAccess);
            nint rawPtr = 0;
            NativeWinRt.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)NativeWinRt.Slot(access.Pointer, 3))(
                access.Pointer, &rawPtr));
            Marshal.Copy(rawPtr, scratch, 0, (int)length);
            output.Write(scratch, 0, (int)length);
        }
        return output.ToArray();
    }

    static CapturedImage DecodeImage(byte[] encodedBytes)
    {
        using var ms = new MemoryStream(encodedBytes, writable: false);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0)
            throw new InvalidDataException("系统 PDF 渲染未生成有效图像。");
        BitmapSource frame = decoder.Frames[0];
        if (frame.Format != PixelFormats.Bgra32)
            frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("系统 PDF 渲染图像尺寸无效。");
        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        frame.CopyPixels(pixels, stride, 0);
        return new CapturedImage(width, height, pixels);
    }

    [StructLayout(LayoutKind.Sequential)] struct NativeSize { public float Width, Height; }
    [StructLayout(LayoutKind.Sequential)] struct NativeColor { public byte A, R, G, B; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _document.Dispose();
        _sourceStream.Dispose();
    }
}
