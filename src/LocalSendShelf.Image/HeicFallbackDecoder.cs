using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Openize.Heic.Decoder;
using Openize.IsoBmff;

namespace LocalSendShelf.Image;

/// <summary>
/// Pure managed HEIC/HEIF fallback decoder powered by Openize.HEIC (BSD-2-derived Openize License, zero native DLLs).
/// Used when Windows WIC lacks the Microsoft Store HEIF/HEVC extensions.
/// </summary>
internal static class HeicFallbackDecoder
{
    internal const int MaxConcurrentFallbackDecodes = 2;
    internal static readonly SemaphoreSlim FallbackDecodeSlots = new(MaxConcurrentFallbackDecodes, MaxConcurrentFallbackDecodes);

    private const int MaxIccProfileBytes = 16 * 1024 * 1024;
    private const uint BoxMeta = 0x6D657461; // 'meta'
    private const uint BoxPitm = 0x7069746D; // 'pitm'
    private const uint BoxIprp = 0x69707270; // 'iprp'
    private const uint BoxIpco = 0x6970636F; // 'ipco'
    private const uint BoxIpma = 0x69706D61; // 'ipma'
    private const uint BoxColr = 0x636F6C72; // 'colr'
    private const uint ColourTypeRicc = 0x72494343; // 'rICC'
    private const uint ColourTypeProf = 0x70726F66; // 'prof'
    private const uint ColourTypeNclx = 0x6E636C78; // 'nclx'
    internal const ushort ColourPrimariesDisplayP3 = 12;

    // Exact linear Display P3 (D65) -> sRGB (D65) 3x3 matrix derived from SMPTE EG 432-1 / Rec. 709 primaries.
    private const float P3ToSrgbR0 = 1.224940176f;
    private const float P3ToSrgbR1 = -0.224940176f;
    private const float P3ToSrgbG0 = -0.042056955f;
    private const float P3ToSrgbG1 = 1.042056955f;
    private const float P3ToSrgbB0 = -0.019637555f;
    private const float P3ToSrgbB1 = -0.078636046f;
    private const float P3ToSrgbB2 = 1.098273600f;

    private const int LinearToSrgbLutSize = 16384;
    private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();
    private static readonly byte[] LinearToSrgbLut = BuildLinearToSrgbLut();

    internal readonly record struct HeicColorInfo(byte[]? IccProfile, ushort? NclxColourPrimaries)
    {
        public bool IsDisplayP3 => IccProfile is null && NclxColourPrimaries == ColourPrimariesDisplayP3;
        public bool HasColorInfo => IccProfile is not null || NclxColourPrimaries is not null;
    }

    public static async Task<(BitmapSource Bitmap, int OriginalWidth, int OriginalHeight)> DecodeAsync(
        Stream input,
        int? maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct,
        bool allowEmbeddedThumbnail = true)
    {
        await FallbackDecodeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return DecodeCore(input, maxPixelSize, targetFormat, ct, allowEmbeddedThumbnail);
        }
        finally
        {
            FallbackDecodeSlots.Release();
        }
    }

    public static (BitmapSource Bitmap, int OriginalWidth, int OriginalHeight) Decode(
        Stream input,
        int? maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct,
        bool allowEmbeddedThumbnail = true)
    {
        FallbackDecodeSlots.Wait(ct);
        try
        {
            return DecodeCore(input, maxPixelSize, targetFormat, ct, allowEmbeddedThumbnail);
        }
        finally
        {
            FallbackDecodeSlots.Release();
        }
    }

    private static (BitmapSource Bitmap, int OriginalWidth, int OriginalHeight) DecodeCore(
        Stream input,
        int? maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct,
        bool allowEmbeddedThumbnail)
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

        ct.ThrowIfCancellationRequested();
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

        ct.ThrowIfCancellationRequested();
        long rawWidth = image.Width;
        long rawHeight = image.Height;
        WicImageCodec.ValidateDimensions(rawWidth, rawHeight);
        ct.ThrowIfCancellationRequested();

        int width = (int)rawWidth;
        int height = (int)rawHeight;

        int decodedWidth = width;
        int decodedHeight = height;
        uint primaryItemId = image.Header?.DefaultFrameId ?? 0;
        uint decodedItemId = primaryItemId;
        byte[]? pixels = null;

        if (allowEmbeddedThumbnail && maxPixelSize is int maxEdge &&
            TryDecodeEmbeddedThumbnail(image, width, height, maxEdge, ct,
                out byte[]? thumbPixels, out int thumbWidth, out int thumbHeight, out uint thumbItemId))
        {
            pixels = thumbPixels;
            decodedWidth = thumbWidth;
            decodedHeight = thumbHeight;
            decodedItemId = thumbItemId;
        }

        if (pixels is null)
        {
            int expectedBytes = checked(width * height * 4);
            ct.ThrowIfCancellationRequested();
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

            decodedWidth = width;
            decodedHeight = height;
            decodedItemId = primaryItemId;
        }

        ct.ThrowIfCancellationRequested();

        HeicColorInfo colorInfo = TryExtractColorInfo(input, decodedItemId != 0 ? decodedItemId : null);
        if (!colorInfo.HasColorInfo && decodedItemId != 0 && primaryItemId != 0 && decodedItemId != primaryItemId)
            colorInfo = TryExtractColorInfo(input, primaryItemId);

        ct.ThrowIfCancellationRequested();

        BitmapSource bitmap;
        if (colorInfo.IsDisplayP3)
        {
            if (maxPixelSize is int edge && (decodedWidth > edge || decodedHeight > edge))
            {
                bitmap = CreateFrozenBgra32Bitmap(pixels, decodedWidth, decodedHeight);
                bitmap = WicImageCodec.ScaleToFit(bitmap, maxPixelSize);
                ct.ThrowIfCancellationRequested();
                bitmap = ConvertDisplayP3BitmapToSrgb(bitmap, targetFormat, ct);
            }
            else
            {
                ApplyDisplayP3ToSrgbBgra32(pixels, checked(decodedWidth * decodedHeight), ct);
                ct.ThrowIfCancellationRequested();
                bitmap = CreateFrozenBgra32Bitmap(pixels, decodedWidth, decodedHeight);
                bitmap = WicImageCodec.ConvertToSrgb(bitmap, null, targetFormat);
            }
        }
        else
        {
            bitmap = CreateFrozenBgra32Bitmap(pixels, decodedWidth, decodedHeight);
            ColorContext? sourceColorContext = WicImageCodec.TryCreateColorContextFromIccBytes(colorInfo.IccProfile);
            bitmap = WicImageCodec.ScaleToFit(bitmap, maxPixelSize);
            ct.ThrowIfCancellationRequested();
            bitmap = WicImageCodec.ConvertToSrgb(bitmap, sourceColorContext, targetFormat);
        }

        ct.ThrowIfCancellationRequested();
        return (bitmap, width, height);
    }

    private static BitmapSource CreateFrozenBgra32Bitmap(byte[] pixels, int width, int height)
    {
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
        return bitmap;
    }

    private static bool TryDecodeEmbeddedThumbnail(
        HeicImage image,
        int primaryWidth,
        int primaryHeight,
        int maxEdge,
        CancellationToken ct,
        out byte[]? pixels,
        out int thumbWidth,
        out int thumbHeight,
        out uint thumbItemId)
    {
        pixels = null;
        thumbWidth = 0;
        thumbHeight = 0;
        thumbItemId = 0;

        try
        {
            ct.ThrowIfCancellationRequested();
            var header = image.Header;
            var iref = header?.Meta?.iref;
            var allFrames = image.AllFrames;
            if (header is null || iref?.references is null || allFrames is null || allFrames.Count <= 1)
                return false;

            uint primaryId = header.DefaultFrameId;
            double primaryAspect = (double)primaryWidth / primaryHeight;

            HeicImageFrame? bestFrame = null;
            long bestArea = long.MaxValue;

            foreach (var reference in iref.references)
            {
                if (reference is null || reference.type != BoxType.thmb)
                    continue;

                if (reference.to_item_ID is null || Array.IndexOf(reference.to_item_ID, primaryId) < 0)
                    continue;

                uint candidateId = reference.from_item_ID;
                if (candidateId == primaryId || !allFrames.TryGetValue(candidateId, out var frame) || frame is null)
                    continue;

                if (!frame.IsImage)
                    continue;

                long fw = frame.Width;
                long fh = frame.Height;
                if (fw <= 0 || fh <= 0 || fw > WicImageCodec.MaxDecodeEdge || fh > WicImageCodec.MaxDecodeEdge ||
                    fw * fh > WicImageCodec.MaxDecodePixels)
                    continue;

                if (fw >= primaryWidth && fh >= primaryHeight)
                    continue;

                if (Math.Max(fw, fh) < maxEdge)
                    continue;

                double thumbAspect = (double)fw / fh;
                if (Math.Abs(thumbAspect - primaryAspect) / primaryAspect > 0.05)
                    continue;

                long area = fw * fh;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestFrame = frame;
                }
            }

            if (bestFrame is null)
                return false;

            ct.ThrowIfCancellationRequested();
            int w = (int)bestFrame.Width;
            int h = (int)bestFrame.Height;
            int expectedBytes = checked(w * h * 4);
            byte[]? decoded = bestFrame.GetByteArray(Openize.Heic.Decoder.PixelFormat.Bgra32);
            ct.ThrowIfCancellationRequested();

            if (decoded is null || decoded.Length < expectedBytes)
                return false;

            pixels = decoded;
            thumbWidth = w;
            thumbHeight = h;
            thumbItemId = bestFrame.ID;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Safely fall back to decoding the primary frame if the embedded thumbnail cannot be decoded.
            return false;
        }
    }

    private static BitmapSource ConvertDisplayP3BitmapToSrgb(
        BitmapSource source,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct)
    {
        BitmapSource bgraSource = source.Format == PixelFormats.Bgra32
            ? source
            : FreezeBitmap(new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0));

        int width = bgraSource.PixelWidth;
        int height = bgraSource.PixelHeight;
        int stride = checked(width * 4);
        byte[] buffer = new byte[checked(stride * height)];
        bgraSource.CopyPixels(buffer, stride, 0);

        ApplyDisplayP3ToSrgbBgra32(buffer, checked(width * height), ct);
        ct.ThrowIfCancellationRequested();

        BitmapSource converted = CreateFrozenBgra32Bitmap(buffer, width, height);
        return WicImageCodec.ConvertToSrgb(converted, null, targetFormat);
    }

    internal static void ApplyDisplayP3ToSrgbBgra32(byte[] bgra, int pixelCount, CancellationToken ct)
    {
        float[] toLinear = SrgbToLinearLut;
        byte[] toSrgb = LinearToSrgbLut;
        int totalBytes = checked(pixelCount * 4);

        for (int i = 0; i < totalBytes; i += 4)
        {
            if ((i & 0x3FFF) == 0)
                ct.ThrowIfCancellationRequested();

            float bLin = toLinear[bgra[i]];
            float gLin = toLinear[bgra[i + 1]];
            float rLin = toLinear[bgra[i + 2]];

            float sr = P3ToSrgbR0 * rLin + P3ToSrgbR1 * gLin;
            float sg = P3ToSrgbG0 * rLin + P3ToSrgbG1 * gLin;
            float sb = P3ToSrgbB0 * rLin + P3ToSrgbB1 * gLin + P3ToSrgbB2 * bLin;

            bgra[i] = toSrgb[ClampToLutIndex(sb)];
            bgra[i + 1] = toSrgb[ClampToLutIndex(sg)];
            bgra[i + 2] = toSrgb[ClampToLutIndex(sr)];
        }
    }

    private static int ClampToLutIndex(float linear)
    {
        if (linear <= 0f) return 0;
        if (linear >= 1f) return LinearToSrgbLutSize;
        return (int)(linear * LinearToSrgbLutSize + 0.5f);
    }

    private static float[] BuildSrgbToLinearLut()
    {
        float[] lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double s = i / 255.0;
            double lin = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            lut[i] = (float)lin;
        }
        return lut;
    }

    private static byte[] BuildLinearToSrgbLut()
    {
        byte[] lut = new byte[LinearToSrgbLutSize + 1];
        for (int i = 0; i <= LinearToSrgbLutSize; i++)
        {
            double lin = (double)i / LinearToSrgbLutSize;
            double s = lin <= 0.0031308
                ? 12.92 * lin
                : 1.055 * Math.Pow(lin, 1.0 / 2.4) - 0.055;
            int quantized = (int)Math.Round(Math.Clamp(s, 0.0, 1.0) * 255.0);
            lut[i] = (byte)quantized;
        }
        return lut;
    }

    private static BitmapSource FreezeBitmap(BitmapSource bitmap)
    {
        if (bitmap.CanFreeze)
            bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Extract raw ICC profile bytes from the primary item's associated ISO BMFF colr ('rICC' or 'prof') box.
    /// Falls back to the first colr box in ipco only when pitm/ipma are absent.
    /// </summary>
    internal static byte[]? TryExtractIccProfile(Stream stream)
        => TryExtractColorInfo(stream).IccProfile;

    /// <summary>
    /// Extract color metadata (ICC profile bytes or nclx colour_primaries) associated with the target item
    /// (defaults to the primary item declared in pitm) under meta -> iprp -> (ipco + ipma).
    /// Falls back to scanning all colr boxes in ipco only when pitm or ipma are absent.
    /// </summary>
    internal static HeicColorInfo TryExtractColorInfo(Stream stream, uint? targetItemId = null)
    {
        try
        {
            if (!stream.CanSeek)
                return default;

            long length = stream.Length;
            if (!TryFindChildBox(stream, 0, length, BoxMeta, out long metaPayloadStart, out long metaEnd))
                return default;

            // 'meta' is a FullBox: 4 bytes of version + flags precede child boxes.
            long metaChildrenStart = metaPayloadStart + 4;
            if (metaChildrenStart > metaEnd)
                return default;

            if (!TryFindChildBox(stream, metaChildrenStart, metaEnd, BoxIprp, out long iprpStart, out long iprpEnd))
                return default;

            if (!TryFindChildBox(stream, iprpStart, iprpEnd, BoxIpco, out long ipcoStart, out long ipcoEnd))
                return default;

            uint? resolvedItemId = targetItemId;
            if (resolvedItemId is null &&
                TryFindChildBox(stream, metaChildrenStart, metaEnd, BoxPitm, out long pitmStart, out long pitmEnd) &&
                TryReadPrimaryItemId(stream, pitmStart, pitmEnd, out uint pitmId))
            {
                resolvedItemId = pitmId;
            }

            HashSet<int>? associatedIndices = null;
            bool filterByAssociation = false;
            if (resolvedItemId is uint itemId)
            {
                if (TryReadAssociatedPropertyIndices(stream, iprpStart, iprpEnd, itemId, out var indices))
                {
                    associatedIndices = indices;
                    filterByAssociation = true;
                }
            }

            byte[]? iccProfile = null;
            ushort? nclxPrimaries = null;

            long cursor = ipcoStart;
            int propertyIndex = 1; // ISO/IEC 23008-12: ipco property indices are 1-based.
            Span<byte> colourTypeBuf = stackalloc byte[4];
            Span<byte> primariesBuf = stackalloc byte[2];

            while (cursor + 8 <= ipcoEnd)
            {
                if (!TryReadBoxHeader(stream, cursor, ipcoEnd, out uint boxType, out long payloadStart, out long boxEnd))
                    break;

                bool isMatch = !filterByAssociation || associatedIndices!.Contains(propertyIndex);
                if (isMatch && boxType == BoxColr && boxEnd - payloadStart > 4)
                {
                    stream.Position = payloadStart;
                    if (TryReadExact(stream, colourTypeBuf))
                    {
                        uint colourType = BinaryPrimitives.ReadUInt32BigEndian(colourTypeBuf);
                        if (colourType is ColourTypeRicc or ColourTypeProf && iccProfile is null)
                        {
                            long iccLen = boxEnd - (payloadStart + 4);
                            if (iccLen is >= 128 and <= MaxIccProfileBytes)
                            {
                                byte[] icc = new byte[iccLen];
                                if (TryReadExact(stream, icc))
                                    iccProfile = icc;
                            }
                        }
                        else if (colourType == ColourTypeNclx && nclxPrimaries is null && boxEnd - (payloadStart + 4) >= 2)
                        {
                            if (TryReadExact(stream, primariesBuf))
                                nclxPrimaries = BinaryPrimitives.ReadUInt16BigEndian(primariesBuf);
                        }
                    }

                    if (iccProfile is not null)
                        break;
                }

                cursor = boxEnd;
                propertyIndex++;
            }

            return new HeicColorInfo(iccProfile, nclxPrimaries);
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException)
        {
            // Ignore malformed optional color metadata.
            return default;
        }
    }

    private static bool TryReadPrimaryItemId(Stream stream, long payloadStart, long boxEnd, out uint itemId)
    {
        itemId = 0;
        if (boxEnd - payloadStart < 6)
            return false;

        stream.Position = payloadStart;
        Span<byte> fullBoxHeader = stackalloc byte[4];
        if (!TryReadExact(stream, fullBoxHeader))
            return false;

        byte version = fullBoxHeader[0];
        if (version == 0)
        {
            Span<byte> id16 = stackalloc byte[2];
            if (!TryReadExact(stream, id16))
                return false;
            itemId = BinaryPrimitives.ReadUInt16BigEndian(id16);
            return true;
        }

        if (boxEnd - payloadStart < 8)
            return false;

        Span<byte> id32 = stackalloc byte[4];
        if (!TryReadExact(stream, id32))
            return false;
        itemId = BinaryPrimitives.ReadUInt32BigEndian(id32);
        return true;
    }

    private static bool TryReadAssociatedPropertyIndices(
        Stream stream,
        long iprpStart,
        long iprpEnd,
        uint targetItemId,
        out HashSet<int> indices)
    {
        indices = [];
        bool foundAnyIpma = false;

        long cursor = iprpStart;
        Span<byte> fullHeader = stackalloc byte[8];
        Span<byte> idBuf = stackalloc byte[4];
        Span<byte> assocBuf = stackalloc byte[2];

        while (cursor + 8 <= iprpEnd)
        {
            if (!TryReadBoxHeader(stream, cursor, iprpEnd, out uint boxType, out long payloadStart, out long boxEnd))
                break;

            if (boxType == BoxIpma && boxEnd - payloadStart >= 8)
            {
                foundAnyIpma = true;
                stream.Position = payloadStart;
                if (TryReadExact(stream, fullHeader))
                {
                    byte version = fullHeader[0];
                    uint flags = ((uint)fullHeader[1] << 16) | ((uint)fullHeader[2] << 8) | fullHeader[3];
                    bool largePropertyIndex = (flags & 1) != 0;
                    int itemIdBytes = version < 1 ? 2 : 4;
                    int assocBytes = largePropertyIndex ? 2 : 1;
                    uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(fullHeader[4..8]);

                    for (uint entry = 0; entry < entryCount; entry++)
                    {
                        if (stream.Position + itemIdBytes + 1 > boxEnd)
                            break;

                        if (!TryReadExact(stream, idBuf[..itemIdBytes]))
                            break;

                        uint entryItemId = version < 1
                            ? BinaryPrimitives.ReadUInt16BigEndian(idBuf[..2])
                            : BinaryPrimitives.ReadUInt32BigEndian(idBuf);

                        int associationCount = stream.ReadByte();
                        if (associationCount < 0)
                            break;

                        long bytesNeeded = (long)associationCount * assocBytes;
                        if (stream.Position + bytesNeeded > boxEnd)
                            break;

                        if (entryItemId == targetItemId)
                        {
                            for (int a = 0; a < associationCount; a++)
                            {
                                if (!TryReadExact(stream, assocBuf[..assocBytes]))
                                    break;

                                int propIndex = largePropertyIndex
                                    ? BinaryPrimitives.ReadUInt16BigEndian(assocBuf) & 0x7FFF
                                    : assocBuf[0] & 0x7F;

                                if (propIndex > 0)
                                    indices.Add(propIndex);
                            }
                        }
                        else
                        {
                            stream.Position += bytesNeeded;
                        }
                    }
                }
            }

            cursor = boxEnd;
        }

        return foundAnyIpma;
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
        if (!TryReadExact(stream, header))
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
            if (!TryReadExact(stream, largeBuf))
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

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer[totalRead..]);
            if (read <= 0)
                return false;
            totalRead += read;
        }
        return true;
    }
}
