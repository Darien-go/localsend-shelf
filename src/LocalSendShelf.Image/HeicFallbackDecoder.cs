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
    private const uint BoxIref = 0x69726566; // 'iref'
    private const uint BoxDimg = 0x64696D67; // 'dimg'
    private const uint BoxIprp = 0x69707270; // 'iprp'
    private const uint BoxIpco = 0x6970636F; // 'ipco'
    private const uint BoxIpma = 0x69706D61; // 'ipma'
    private const uint BoxColr = 0x636F6C72; // 'colr'
    private const uint ColourTypeRicc = 0x72494343; // 'rICC'
    private const uint ColourTypeProf = 0x70726F66; // 'prof'
    private const uint ColourTypeNclx = 0x6E636C78; // 'nclx'
    internal const ushort ColourPrimariesDisplayP3 = 12;
    internal const ushort TransferBt709 = 1;
    internal const ushort TransferSmpte170M = 6;
    internal const ushort TransferSrgb = 13;
    internal const ushort TransferBt2020_10Bit = 14;
    internal const ushort TransferBt2020_12Bit = 15;
    internal const ushort TransferPq = 16;
    internal const ushort TransferHlg = 18;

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

    internal readonly record struct HeicColorInfo(
        byte[]? IccProfile,
        ushort? NclxColourPrimaries,
        ushort? NclxTransferCharacteristics = null,
        ushort? NclxMatrixCoefficients = null,
        bool? NclxFullRange = null)
    {
        public bool IsSdrTransfer => NclxTransferCharacteristics is
            TransferBt709 or TransferSmpte170M or TransferSrgb or TransferBt2020_10Bit or TransferBt2020_12Bit;

        public bool IsDisplayP3 => IccProfile is null
            && NclxColourPrimaries == ColourPrimariesDisplayP3
            && IsSdrTransfer;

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

    public static async Task<(BitmapSource ThumbBitmap, BitmapSource? FullResBitmap, int OriginalWidth, int OriginalHeight, bool UsedEmbeddedThumbnail)> DecodeForThumbnailAsync(
        Stream input,
        int maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        Func<bool>? tryAcquireFullResSlot,
        Action? releaseFullResSlot,
        CancellationToken ct)
    {
        await FallbackDecodeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return DecodeForThumbnailCore(
                input, maxPixelSize, targetFormat, tryAcquireFullResSlot, releaseFullResSlot, ct);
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

    private static (HeicImage Image, int Width, int Height, uint PrimaryItemId) LoadValidatedImage(
        Stream input,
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

        return (image, (int)rawWidth, (int)rawHeight, image.Header?.DefaultFrameId ?? 0);
    }

    private static byte[] DecodePrimaryPixels(HeicImage image, int width, int height, CancellationToken ct)
    {
        int expectedBytes = checked(width * height * 4);
        ct.ThrowIfCancellationRequested();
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

        return pixels;
    }

    private static HeicColorInfo ResolveColorInfo(Stream input, uint decodedItemId, uint primaryItemId)
    {
        HeicColorInfo colorInfo = TryExtractColorInfo(input, decodedItemId != 0 ? decodedItemId : null);
        if (!colorInfo.HasColorInfo && decodedItemId != 0 && primaryItemId != 0 && decodedItemId != primaryItemId)
            colorInfo = TryExtractColorInfo(input, primaryItemId);
        return colorInfo;
    }

    private static BitmapSource BuildOutputBitmap(
        byte[] pixels,
        int decodedWidth,
        int decodedHeight,
        int? maxPixelSize,
        HeicColorInfo colorInfo,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct)
    {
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
        return bitmap;
    }

    private static (BitmapSource ThumbBitmap, BitmapSource? FullResBitmap, int OriginalWidth, int OriginalHeight, bool UsedEmbeddedThumbnail) DecodeForThumbnailCore(
        Stream input,
        int maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        Func<bool>? tryAcquireFullResSlot,
        Action? releaseFullResSlot,
        CancellationToken ct)
    {
        var (image, width, height, primaryItemId) = LoadValidatedImage(input, ct);

        // Always prefer the embedded HEIC 'thmb' thumbnail first so grid thumbnails render
        // in milliseconds without blocking behind full-resolution software H.265 decoding.
        if (TryDecodeEmbeddedThumbnail(image, width, height, maxPixelSize, ct,
                out byte[]? thumbPixels, out int thumbWidth, out int thumbHeight, out uint thumbItemId))
        {
            ct.ThrowIfCancellationRequested();
            HeicColorInfo thumbColor = ResolveColorInfo(input, thumbItemId, primaryItemId);
            ct.ThrowIfCancellationRequested();
            BitmapSource fastThumb = BuildOutputBitmap(
                thumbPixels!, thumbWidth, thumbHeight, maxPixelSize, thumbColor, targetFormat, ct);
            return (fastThumb, null, width, height, true);
        }

        // No usable embedded thumbnail: fall back to full-resolution software decode of the primary frame.
        byte[] pixels = DecodePrimaryPixels(image, width, height, ct);
        ct.ThrowIfCancellationRequested();
        HeicColorInfo colorInfo = ResolveColorInfo(input, primaryItemId, primaryItemId);
        ct.ThrowIfCancellationRequested();

        // Only retain the full-resolution bitmap for compatible JPEG warmup if a bounded slot is available,
        // preventing multiple ~195MB (48MP) bitmaps from accumulating in memory simultaneously.
        bool keepFullRes = tryAcquireFullResSlot is not null && tryAcquireFullResSlot();
        if (keepFullRes)
        {
            try
            {
                BitmapSource fullResBitmap = BuildOutputBitmap(
                    pixels, width, height, maxPixelSize: null, colorInfo, targetFormat, ct);
                BitmapSource thumbBitmap = WicImageCodec.ScaleToFit(fullResBitmap, maxPixelSize);
                ct.ThrowIfCancellationRequested();
                return (thumbBitmap, fullResBitmap, width, height, false);
            }
            catch
            {
                releaseFullResSlot?.Invoke();
                throw;
            }
        }

        BitmapSource scaledThumb = BuildOutputBitmap(
            pixels, width, height, maxPixelSize, colorInfo, targetFormat, ct);
        return (scaledThumb, null, width, height, false);
    }

    private static (BitmapSource Bitmap, int OriginalWidth, int OriginalHeight) DecodeCore(
        Stream input,
        int? maxPixelSize,
        System.Windows.Media.PixelFormat targetFormat,
        CancellationToken ct,
        bool allowEmbeddedThumbnail)
    {
        var (image, width, height, primaryItemId) = LoadValidatedImage(input, ct);

        int decodedWidth = width;
        int decodedHeight = height;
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
            pixels = DecodePrimaryPixels(image, width, height, ct);
            decodedWidth = width;
            decodedHeight = height;
            decodedItemId = primaryItemId;
        }

        ct.ThrowIfCancellationRequested();
        HeicColorInfo colorInfo = ResolveColorInfo(input, decodedItemId, primaryItemId);
        ct.ThrowIfCancellationRequested();

        BitmapSource bitmap = BuildOutputBitmap(
            pixels, decodedWidth, decodedHeight, maxPixelSize, colorInfo, targetFormat, ct);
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
    /// Extract color metadata (ICC profile bytes or 7-byte nclx CICP fields) associated with the target item
    /// (defaults to the primary item declared in pitm) under meta -> iprp -> (ipco + ipma).
    /// When the target item has no direct colr property, follows meta -> iref 'dimg' references (e.g. Apple HEIC
    /// image grids) to inherit the first referenced tile's colr property.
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

            if (resolvedItemId is uint itemId)
            {
                if (TryReadAssociatedPropertyIndices(stream, iprpStart, iprpEnd, itemId, out var primaryIndices))
                {
                    HeicColorInfo directColor = ReadColorInfoFromIpco(stream, ipcoStart, ipcoEnd, primaryIndices);
                    if (directColor.HasColorInfo)
                        return directColor;

                    // Derived grid items (such as Apple iPhone HEIC grids) often attach colr only to
                    // their underlying 'dimg' tile items rather than directly to the grid item itself.
                    List<uint>? dimgTargets = TryReadDimgTargets(stream, metaChildrenStart, metaEnd, itemId);
                    if (dimgTargets is { Count: > 0 })
                    {
                        var colrBoxes = IndexColrProperties(stream, ipcoStart, ipcoEnd);
                        if (colrBoxes.Count > 0)
                        {
                            var tileSet = new HashSet<uint>(dimgTargets);
                            var tileAssociations = ReadAssociatedPropertyIndicesForItems(
                                stream, iprpStart, iprpEnd, tileSet);

                            foreach (uint tileId in dimgTargets)
                            {
                                if (!tileAssociations.TryGetValue(tileId, out var tileIndices) || tileIndices.Count == 0)
                                    continue;

                                HeicColorInfo tileColor = ReadColorInfoFromIndexedColr(stream, colrBoxes, tileIndices);
                                if (tileColor.HasColorInfo)
                                    return tileColor;
                            }
                        }
                    }

                    return default;
                }
            }

            return ReadColorInfoFromIpco(stream, ipcoStart, ipcoEnd, associatedIndices: null);
        }
        catch (Exception ex) when (ex is IOException or ArgumentOutOfRangeException or InvalidOperationException
            or OverflowException)
        {
            // Ignore malformed optional color metadata.
            return default;
        }
    }

    private readonly record struct BoxRange(long PayloadStart, long BoxEnd);

    private static Dictionary<int, BoxRange> IndexColrProperties(Stream stream, long ipcoStart, long ipcoEnd)
    {
        var result = new Dictionary<int, BoxRange>();
        long cursor = ipcoStart;
        int propertyIndex = 1; // ISO/IEC 23008-12: ipco property indices are 1-based.

        while (cursor + 8 <= ipcoEnd)
        {
            if (!TryReadBoxHeader(stream, cursor, ipcoEnd, out uint boxType, out long payloadStart, out long boxEnd))
                break;

            if (boxType == BoxColr && boxEnd - payloadStart > 4)
                result[propertyIndex] = new BoxRange(payloadStart, boxEnd);

            cursor = boxEnd;
            propertyIndex++;
        }

        return result;
    }

    private static HeicColorInfo ReadColorInfoFromIpco(
        Stream stream,
        long ipcoStart,
        long ipcoEnd,
        HashSet<int>? associatedIndices)
    {
        if (associatedIndices is not null && associatedIndices.Count == 0)
            return default;

        byte[]? iccProfile = null;
        HeicColorInfo nclxInfo = default;

        long cursor = ipcoStart;
        int propertyIndex = 1; // ISO/IEC 23008-12: ipco property indices are 1-based.

        while (cursor + 8 <= ipcoEnd)
        {
            if (!TryReadBoxHeader(stream, cursor, ipcoEnd, out uint boxType, out long payloadStart, out long boxEnd))
                break;

            bool isMatch = associatedIndices is null || associatedIndices.Contains(propertyIndex);
            if (isMatch && boxType == BoxColr && boxEnd - payloadStart > 4)
            {
                ReadColrPayload(stream, payloadStart, boxEnd, ref iccProfile, ref nclxInfo);
                if (iccProfile is not null)
                    break;
            }

            cursor = boxEnd;
            propertyIndex++;
        }

        return CombineColorInfo(iccProfile, nclxInfo);
    }

    private static HeicColorInfo ReadColorInfoFromIndexedColr(
        Stream stream,
        Dictionary<int, BoxRange> colrBoxes,
        HashSet<int> associatedIndices)
    {
        byte[]? iccProfile = null;
        HeicColorInfo nclxInfo = default;

        foreach (int propertyIndex in associatedIndices.OrderBy(i => i))
        {
            if (!colrBoxes.TryGetValue(propertyIndex, out var range))
                continue;

            ReadColrPayload(stream, range.PayloadStart, range.BoxEnd, ref iccProfile, ref nclxInfo);
            if (iccProfile is not null)
                break;
        }

        return CombineColorInfo(iccProfile, nclxInfo);
    }

    private static void ReadColrPayload(
        Stream stream,
        long payloadStart,
        long boxEnd,
        ref byte[]? iccProfile,
        ref HeicColorInfo nclxInfo)
    {
        long dataLength = boxEnd - (payloadStart + 4);
        if (dataLength <= 0)
            return;

        stream.Position = payloadStart;
        Span<byte> colourTypeBuf = stackalloc byte[4];
        if (!TryReadExact(stream, colourTypeBuf))
            return;

        uint colourType = BinaryPrimitives.ReadUInt32BigEndian(colourTypeBuf);
        if (colourType is ColourTypeRicc or ColourTypeProf && iccProfile is null)
        {
            if (dataLength is >= 128 and <= MaxIccProfileBytes)
            {
                byte[] icc = new byte[dataLength];
                if (TryReadExact(stream, icc))
                    iccProfile = icc;
            }
        }
        else if (colourType == ColourTypeNclx && !nclxInfo.HasColorInfo && dataLength >= 7)
        {
            // ISO/IEC 14496-12 §12.1.5: nclx payload is 7 bytes:
            // uint16 colour_primaries, uint16 transfer_characteristics, uint16 matrix_coefficients, uint8 full_range_flag.
            Span<byte> nclxBuf = stackalloc byte[7];
            if (TryReadExact(stream, nclxBuf))
            {
                ushort primaries = BinaryPrimitives.ReadUInt16BigEndian(nclxBuf[0..2]);
                ushort transfer = BinaryPrimitives.ReadUInt16BigEndian(nclxBuf[2..4]);
                ushort matrix = BinaryPrimitives.ReadUInt16BigEndian(nclxBuf[4..6]);
                bool fullRange = (nclxBuf[6] & 0x80) != 0;
                nclxInfo = new HeicColorInfo(null, primaries, transfer, matrix, fullRange);
            }
        }
    }

    private static HeicColorInfo CombineColorInfo(byte[]? iccProfile, HeicColorInfo nclxInfo)
        => iccProfile is not null
            ? new HeicColorInfo(
                iccProfile,
                nclxInfo.NclxColourPrimaries,
                nclxInfo.NclxTransferCharacteristics,
                nclxInfo.NclxMatrixCoefficients,
                nclxInfo.NclxFullRange)
            : nclxInfo;

    /// <summary>
    /// Parse meta -> iref FullBox (version 0: 16-bit item IDs; version 1: 32-bit item IDs) and return
    /// ordered target item IDs referenced via 'dimg' from <paramref name="fromItemId"/>.
    /// </summary>
    private static List<uint>? TryReadDimgTargets(
        Stream stream,
        long metaChildrenStart,
        long metaEnd,
        uint fromItemId)
    {
        List<uint>? targets = null;
        HashSet<uint>? seen = null;

        long cursor = metaChildrenStart;
        Span<byte> fullBoxHeader = stackalloc byte[4];
        Span<byte> idBuf = stackalloc byte[4];
        Span<byte> countBuf = stackalloc byte[2];

        while (cursor + 8 <= metaEnd)
        {
            if (!TryReadBoxHeader(stream, cursor, metaEnd, out uint boxType, out long payloadStart, out long boxEnd))
                break;

            if (boxType == BoxIref && boxEnd - payloadStart >= 4)
            {
                stream.Position = payloadStart;
                if (TryReadExact(stream, fullBoxHeader))
                {
                    byte version = fullBoxHeader[0];
                    if (version <= 1)
                    {
                        int idBytes = version == 0 ? 2 : 4;
                        long refCursor = payloadStart + 4;

                        while (refCursor + 8 <= boxEnd)
                        {
                            if (!TryReadBoxHeader(stream, refCursor, boxEnd, out uint refType, out long refPayloadStart, out long refEnd))
                                break;

                            if (refType == BoxDimg && refEnd - refPayloadStart >= idBytes + 2)
                            {
                                stream.Position = refPayloadStart;
                                if (TryReadExact(stream, idBuf[..idBytes]) && TryReadExact(stream, countBuf))
                                {
                                    uint entryFromId = version == 0
                                        ? BinaryPrimitives.ReadUInt16BigEndian(idBuf[..2])
                                        : BinaryPrimitives.ReadUInt32BigEndian(idBuf);
                                    ushort referenceCount = BinaryPrimitives.ReadUInt16BigEndian(countBuf);

                                    if (entryFromId == fromItemId && referenceCount > 0)
                                    {
                                        long remainingBytes = refEnd - stream.Position;
                                        long maxPossible = remainingBytes / idBytes;
                                        int safeCount = (int)Math.Min(referenceCount, maxPossible);

                                        for (int i = 0; i < safeCount; i++)
                                        {
                                            if (!TryReadExact(stream, idBuf[..idBytes]))
                                                break;

                                            uint toItemId = version == 0
                                                ? BinaryPrimitives.ReadUInt16BigEndian(idBuf[..2])
                                                : BinaryPrimitives.ReadUInt32BigEndian(idBuf);

                                            if (toItemId == fromItemId)
                                                continue;

                                            seen ??= [];
                                            if (seen.Add(toItemId))
                                            {
                                                targets ??= [];
                                                targets.Add(toItemId);
                                            }
                                        }
                                    }
                                }
                            }

                            refCursor = refEnd;
                        }
                    }
                }
            }

            cursor = boxEnd;
        }

        return targets;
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
        var singleTarget = new HashSet<uint> { targetItemId };
        bool foundAnyIpma = TryReadAssociatedPropertyIndicesCore(
            stream, iprpStart, iprpEnd, singleTarget, out var map);
        indices = map.TryGetValue(targetItemId, out var found) ? found : [];
        return foundAnyIpma;
    }

    private static Dictionary<uint, HashSet<int>> ReadAssociatedPropertyIndicesForItems(
        Stream stream,
        long iprpStart,
        long iprpEnd,
        HashSet<uint> targetItemIds)
    {
        TryReadAssociatedPropertyIndicesCore(stream, iprpStart, iprpEnd, targetItemIds, out var map);
        return map;
    }

    private static bool TryReadAssociatedPropertyIndicesCore(
        Stream stream,
        long iprpStart,
        long iprpEnd,
        HashSet<uint> targetItemIds,
        out Dictionary<uint, HashSet<int>> associations)
    {
        associations = [];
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

                        if (targetItemIds.Contains(entryItemId))
                        {
                            if (!associations.TryGetValue(entryItemId, out var set))
                            {
                                set = [];
                                associations[entryItemId] = set;
                            }

                            for (int a = 0; a < associationCount; a++)
                            {
                                if (!TryReadExact(stream, assocBuf[..assocBytes]))
                                    break;

                                int propIndex = largePropertyIndex
                                    ? BinaryPrimitives.ReadUInt16BigEndian(assocBuf) & 0x7FFF
                                    : assocBuf[0] & 0x7F;

                                if (propIndex > 0)
                                    set.Add(propIndex);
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
