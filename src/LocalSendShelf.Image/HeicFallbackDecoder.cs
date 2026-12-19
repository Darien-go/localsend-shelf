using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Openize.Heic.Decoder;

namespace LocalSendShelf.Image;

/// <summary>
/// Pure managed HEIC/HEIF fallback decoder powered by Openize.HEIC (BSD-2-derived Openize License, zero native DLLs).
/// Used when Windows WIC lacks the Microsoft Store HEIF/HEVC extensions.
/// </summary>
internal static class HeicFallbackDecoder
{
    private const int MaxIccProfileBytes = 16 * 1024 * 1024;
    private const uint BoxMeta = 0x6D657461; // 'meta'
    private const uint BoxIprp = 0x69707270; // 'iprp'
    private const uint BoxIpco = 0x6970636F; // 'ipco'
    private const uint BoxColr = 0x636F6C72; // 'colr'
    private const uint ColourTypeRicc = 0x72494343; // 'rICC'
    private const uint ColourTypeProf = 0x70726F66; // 'prof'

    public static (BitmapSource Bitmap, int OriginalWidth, int OriginalHeight) Decode(
        Stream input,
        int? maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        input.Position = 0;

        bool canLoad;
        try
        {
            canLoad = HeicImage.CanLoad(input);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException("Cannot inspect HEIC/HEIF header.", ex);
        }

        if (!canLoad)
            throw new InvalidDataException("File does not contain a valid HEIC/HEIF header.");

        input.Position = 0;
        HeicImage image;
        try
        {
            // Reads ISO BMFF container metadata only; does not decode pixels.
            image = HeicImage.Load(input);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException("Cannot read HEIC/HEIF image metadata.", ex);
        }

        long rawWidth = image.Width;
        long rawHeight = image.Height;
        WicImageCodec.ValidateDimensions(rawWidth, rawHeight);
        ct.ThrowIfCancellationRequested();

        int width = (int)rawWidth;
        int height = (int)rawHeight;
        int expectedBytes = checked(width * height * 4);

        byte[]? pixels;
        try
        {
            pixels = image.GetByteArray(Openize.Heic.Decoder.PixelFormat.Bgra32);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException("Failed to decode HEIC/HEIF pixel data.", ex);
        }

        if (pixels is null || pixels.Length < expectedBytes)
            throw new InvalidDataException("Decoded HEIC/HEIF pixel buffer is incomplete.");

        ct.ThrowIfCancellationRequested();

        BitmapSource bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            pixels,
            width * 4);
        if (bitmap.CanFreeze)
            bitmap.Freeze();

        byte[]? iccBytes = TryExtractIccProfile(input);
        ColorContext? sourceColorContext = WicImageCodec.TryCreateColorContextFromIccBytes(iccBytes);

        bitmap = WicImageCodec.ScaleToFit(bitmap, maxPixelSize);
        bitmap = WicImageCodec.ConvertToSrgb(bitmap, sourceColorContext, targetFormat);
        ct.ThrowIfCancellationRequested();

        return (bitmap, width, height);
    }

    /// <summary>
    /// Extract raw ICC profile bytes from an ISO BMFF colr ('rICC' or 'prof') box under meta -> iprp -> ipco.
    /// </summary>
    internal static byte[]? TryExtractIccProfile(Stream stream)
    {
        try
        {
            if (!stream.CanSeek)
                return null;

            long length = stream.Length;
            if (!TryFindChildBox(stream, 0, length, BoxMeta, out long metaPayloadStart, out long metaEnd))
                return null;

            // 'meta' is a FullBox: 4 bytes of version + flags precede child boxes.
            long metaChildrenStart = metaPayloadStart + 4;
            if (metaChildrenStart > metaEnd)
                return null;

            if (!TryFindChildBox(stream, metaChildrenStart, metaEnd, BoxIprp, out long iprpStart, out long iprpEnd))
                return null;

            if (!TryFindChildBox(stream, iprpStart, iprpEnd, BoxIpco, out long ipcoStart, out long ipcoEnd))
                return null;

            long cursor = ipcoStart;
            Span<byte> colourTypeBuf = stackalloc byte[4];
            while (cursor + 8 <= ipcoEnd)
            {
                if (!TryReadBoxHeader(stream, cursor, ipcoEnd, out uint boxType, out long payloadStart, out long boxEnd))
                    break;

                if (boxType == BoxColr && boxEnd - payloadStart > 4)
                {
                    stream.Position = payloadStart;
                    if (stream.Read(colourTypeBuf) == 4)
                    {
                        uint colourType = BinaryPrimitives.ReadUInt32BigEndian(colourTypeBuf);
                        if (colourType is ColourTypeRicc or ColourTypeProf)
                        {
                            long iccLen = boxEnd - (payloadStart + 4);
                            if (iccLen is >= 128 and <= MaxIccProfileBytes)
                            {
                                byte[] icc = new byte[iccLen];
                                if (stream.Read(icc, 0, icc.Length) == icc.Length)
                                    return icc;
                            }
                        }
                    }
                }

                cursor = boxEnd;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException)
        {
            // Ignore malformed optional color metadata.
        }

        return null;
    }

    private static bool TryFindChildBox(
        Stream stream,
        long start,
        long end,
        uint targetType,
        out long payloadStart,
        out long boxEnd)
    {
        payloadStart = 0;
        boxEnd = 0;

        long cursor = start;
        while (cursor + 8 <= end)
        {
            if (!TryReadBoxHeader(stream, cursor, end, out uint boxType, out long childPayloadStart, out long childEnd))
                return false;

            if (boxType == targetType)
            {
                payloadStart = childPayloadStart;
                boxEnd = childEnd;
                return true;
            }

            cursor = childEnd;
        }

        return false;
    }

    private static bool TryReadBoxHeader(
        Stream stream,
        long offset,
        long parentEnd,
        out uint boxType,
        out long payloadStart,
        out long boxEnd)
    {
        boxType = 0;
        payloadStart = 0;
        boxEnd = 0;

        if (offset < 0 || offset + 8 > parentEnd)
            return false;

        stream.Position = offset;
        Span<byte> header = stackalloc byte[8];
        if (stream.Read(header) != 8)
            return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        boxType = BinaryPrimitives.ReadUInt32BigEndian(header[4..8]);

        long boxSize;
        long headerSize;
        if (size32 == 0)
        {
            boxSize = parentEnd - offset;
            headerSize = 8;
        }
        else if (size32 == 1)
        {
            if (offset + 16 > parentEnd)
                return false;

            Span<byte> largeBuf = stackalloc byte[8];
            if (stream.Read(largeBuf) != 8)
                return false;

            ulong largeSize = BinaryPrimitives.ReadUInt64BigEndian(largeBuf);
            if (largeSize < 16 || largeSize > (ulong)(parentEnd - offset))
                return false;

            boxSize = (long)largeSize;
            headerSize = 16;
        }
        else
        {
            boxSize = size32;
            headerSize = 8;
        }

        if (boxSize < headerSize || offset + boxSize > parentEnd)
            return false;

        payloadStart = offset + headerSize;
        boxEnd = offset + boxSize;
        return true;
    }
}
