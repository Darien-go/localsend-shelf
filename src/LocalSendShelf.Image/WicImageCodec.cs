using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LocalSendShelf.Image;

internal static class WicImageCodec
{
    public const int MaxDecodeEdge = 25_000;
    public const long MaxDecodePixels = 100_000_000;

    private static readonly string[] OrientationQueries =
    [
        "System.Photo.Orientation",
        "/app1/ifd/{ushort=274}",
        "/ifd/{ushort=274}",
        "/xmp/tiff:Orientation"
    ];

    public static void ValidateDimensions(long width, long height)
    {
        if (width <= 0 || height <= 0 || width > MaxDecodeEdge || height > MaxDecodeEdge ||
            width * height > MaxDecodePixels)
            throw new InvalidDataException($"Image dimensions outside decode limits ({width}x{height}).");
    }

    public static (BitmapSource Bitmap, int OriginalWidth, int OriginalHeight) Decode(
        Stream input,
        bool isHeic,
        bool isJpeg,
        int? maxPixelSize,
        PixelFormat targetFormat,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        BitmapDecoder decoder = BitmapDecoder.Create(
            input,
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.DelayCreation,
            BitmapCacheOption.None);

        if (decoder.Frames.Count == 0)
            throw new InvalidDataException("Image contains no decodable frames.");

        BitmapFrame frame = decoder.Frames[0];
        int rawWidth = frame.PixelWidth;
        int rawHeight = frame.PixelHeight;
        ValidateDimensions(rawWidth, rawHeight);
        ct.ThrowIfCancellationRequested();

        // Windows WIC HEIF decoder already applies HEIF irot/imir transformative properties.
        int orientation = isHeic ? 1 : ReadExifOrientation(frame.Metadata as BitmapMetadata);
        bool swapsAxes = orientation is 5 or 6 or 7 or 8;
        int displayWidth = swapsAxes ? rawHeight : rawWidth;
        int displayHeight = swapsAxes ? rawWidth : rawHeight;

        ColorContext? sourceColorContext = frame.ColorContexts is { Count: > 0 } contexts ? contexts[0] : null;

        BitmapSource source;
        if (maxPixelSize is int edge && (isJpeg || decoder is JpegBitmapDecoder) &&
            (rawWidth > edge || rawHeight > edge))
        {
            // Use WIC's native JPEG IDCT downsampler to avoid allocating full-resolution buffers for huge JPEGs.
            input.Position = 0;
            var downsampled = new BitmapImage();
            downsampled.BeginInit();
            downsampled.CacheOption = BitmapCacheOption.OnLoad;
            downsampled.CreateOptions = BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile;
            if (rawWidth >= rawHeight)
                downsampled.DecodePixelWidth = edge;
            else
                downsampled.DecodePixelHeight = edge;
            downsampled.StreamSource = input;
            downsampled.EndInit();
            downsampled.Freeze();
            source = downsampled;
        }
        else
        {
            source = frame;
        }

        ct.ThrowIfCancellationRequested();
        source = ApplyOrientation(source, orientation);
        source = ScaleToFit(source, maxPixelSize);
        source = ConvertToSrgb(source, sourceColorContext, targetFormat);
        ct.ThrowIfCancellationRequested();

        return (source, displayWidth, displayHeight);
    }

    public static BitmapSource ApplyOrientation(BitmapSource source, int orientation)
        => orientation switch
        {
            2 => Freeze(new TransformedBitmap(source, new ScaleTransform(-1, 1))),
            3 => Freeze(new TransformedBitmap(source, new RotateTransform(180))),
            4 => Freeze(new TransformedBitmap(source, new ScaleTransform(1, -1))),
            5 => Freeze(new TransformedBitmap(
                new TransformedBitmap(source, new RotateTransform(90)),
                new ScaleTransform(-1, 1))),
            6 => Freeze(new TransformedBitmap(source, new RotateTransform(90))),
            7 => Freeze(new TransformedBitmap(
                new TransformedBitmap(source, new RotateTransform(90)),
                new ScaleTransform(1, -1))),
            8 => Freeze(new TransformedBitmap(source, new RotateTransform(270))),
            _ => source
        };

    public static BitmapSource ScaleToFit(BitmapSource source, int? maxPixelSize)
    {
        if (maxPixelSize is not int maxEdge)
            return source;

        if (source.PixelWidth <= maxEdge && source.PixelHeight <= maxEdge)
            return source;

        double scale = Math.Min((double)maxEdge / source.PixelWidth, (double)maxEdge / source.PixelHeight);
        return Freeze(new TransformedBitmap(source, new ScaleTransform(scale, scale)));
    }

    public static BitmapSource ConvertToSrgb(
        BitmapSource source,
        ColorContext? sourceColorContext,
        PixelFormat targetFormat)
    {
        if (sourceColorContext is not null)
        {
            try
            {
                BitmapSource input = IsIndexedFormat(source.Format)
                    ? Freeze(new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0))
                    : source;

                var srgbContext = CreateSrgbColorContext();
                var converted = new ColorConvertedBitmap(input, sourceColorContext, srgbContext, targetFormat);

                // Probe 1x1 pixel immediately so a malformed ICC profile degrades safely here instead of during encode.
                int bytesPerPixel = (targetFormat.BitsPerPixel + 7) / 8;
                byte[] probe = new byte[Math.Max(4, bytesPerPixel)];
                converted.CopyPixels(new Int32Rect(0, 0, 1, 1), probe, probe.Length, 0);
                return Freeze(converted);
            }
            catch (Exception ex) when (ex is FileFormatException or COMException or InvalidOperationException
                or NotSupportedException or ArgumentException)
            {
                // Malformed or incompatible ICC profile: fall back safely to pixel colorspace without crashing.
            }
        }

        if (source.Format == targetFormat)
            return source;

        return Freeze(new FormatConvertedBitmap(source, targetFormat, null, 0));
    }

    public static byte[] EncodeJpeg(BitmapSource source, int quality, string? comment = null)
    {
        var srgbContext = CreateSrgbColorContext();
        var contexts = new ReadOnlyCollection<ColorContext>([srgbContext]);

        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source, null, null, contexts));

        using var ms = new MemoryStream();
        encoder.Save(ms);
        byte[] bytes = ms.ToArray();
        return string.IsNullOrEmpty(comment) ? bytes : JpegMetadataCodec.InjectComment(bytes, comment);
    }

    public static byte[] EncodePng(BitmapSource source)
    {
        var srgbContext = CreateSrgbColorContext();
        var contexts = new ReadOnlyCollection<ColorContext>([srgbContext]);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source, null, null, contexts));

        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Construct an in-memory WIC ColorContext from raw ICC bytes without touching disk or leaking file handles.
    /// </summary>
    public static ColorContext? TryCreateColorContextFromIccBytes(byte[]? iccBytes)
    {
        if (iccBytes is null || iccBytes.Length < 128)
            return null;

        try
        {
            using var ms = new MemoryStream(iccBytes.Length + 128);
            ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

            byte[] ihdr = new byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), 1);
            ihdr[8] = 8; // bit depth
            ihdr[9] = 2; // RGB
            WritePngChunk(ms, "IHDR", ihdr);

            using (var iccp = new MemoryStream(iccBytes.Length + 32))
            {
                iccp.Write("icc\0"u8);
                iccp.WriteByte(0); // zlib deflate
                using (var zlib = new ZLibStream(iccp, CompressionLevel.Fastest, leaveOpen: true))
                    zlib.Write(iccBytes, 0, iccBytes.Length);
                WritePngChunk(ms, "iCCP", iccp.ToArray());
            }

            using (var idat = new MemoryStream(16))
            {
                using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
                    zlib.Write([0, 0, 0, 0]);
                WritePngChunk(ms, "IDAT", idat.ToArray());
            }

            WritePngChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);

            ms.Position = 0;
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames is [{ ColorContexts: { Count: > 0 } contexts }] ? contexts[0] : null;
        }
        catch (Exception ex) when (ex is FileFormatException or COMException or InvalidOperationException
            or NotSupportedException or ArgumentException or IOException)
        {
            return null;
        }
    }

    public static ColorContext CreateSrgbColorContext()
        => new(PixelFormats.Bgra32);

    private static int ReadExifOrientation(BitmapMetadata? metadata)
    {
        if (metadata is null)
            return 1;

        foreach (string query in OrientationQueries)
        {
            try
            {
                if (!metadata.ContainsQuery(query))
                    continue;

                object? value = metadata.GetQuery(query);
                int orientation = value switch
                {
                    ushort u => u,
                    short s => s,
                    int i => i,
                    uint ui => (int)ui,
                    byte b => b,
                    string str when int.TryParse(str, out int parsed) => parsed,
                    _ => 1
                };

                if (orientation is >= 1 and <= 8)
                    return orientation;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException
                or ArgumentException or COMException)
            {
                // Format does not support this metadata query.
            }
        }

        return 1;
    }

    private static bool IsIndexedFormat(PixelFormat format)
        => format == PixelFormats.Indexed1
        || format == PixelFormats.Indexed2
        || format == PixelFormats.Indexed4
        || format == PixelFormats.Indexed8;

    private static BitmapSource Freeze(BitmapSource bitmap)
    {
        if (bitmap.CanFreeze)
            bitmap.Freeze();
        return bitmap;
    }

    private static void WritePngChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);

        byte[] typeAndData = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type).CopyTo(typeAndData, 0);
        data.CopyTo(typeAndData.AsSpan(4));
        stream.Write(typeAndData, 0, typeAndData.Length);

        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, ComputeCrc32(typeAndData));
        stream.Write(crc);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
