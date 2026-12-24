using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.Image;

public sealed class ImagePipelineService : IImagePipelineService
{
    private const int ThumbnailQuality = 82;
    internal const int MaxCompatibleFileNameStemLength = 80;
    internal const int MaxConcurrentFullResWarmups = 1;
    private static readonly SemaphoreSlim DecodeSlots = new(Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2)));
    internal static readonly SemaphoreSlim FullResWarmupSlots = new(MaxConcurrentFullResWarmups, MaxConcurrentFullResWarmups);
    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };
    private readonly string _cacheRootDirectory;
    private readonly bool _forceHeicFallbackDecoder;

    public ImagePipelineService()
        : this(AppConstants.GetDefaultCacheDirectory(), forceHeicFallbackDecoder: false)
    {
    }

    public ImagePipelineService(string cacheRootDirectory)
        : this(cacheRootDirectory, forceHeicFallbackDecoder: false)
    {
    }

    internal ImagePipelineService(string cacheRootDirectory, bool forceHeicFallbackDecoder)
    {
        _cacheRootDirectory = Path.GetFullPath(cacheRootDirectory);
        _forceHeicFallbackDecoder = forceHeicFallbackDecoder;
    }

    public Task<ThumbnailResult> GetOrCreateThumbnailAsync(
        string originalPath,
        int maxPixelSize = 320,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixelSize);
            var source = GetSource(originalPath);
            string hash = CacheKey(source, maxPixelSize, ThumbnailQuality);
            string path = Path.Combine(_cacheRootDirectory, "thumbs", hash + ".jpg");
            return SharedRequest<ThumbnailResult>.RunAsync(path, token =>
            {
                CacheFiles.EnsureDirectories(_cacheRootDirectory);
                if (ReadThumbnail(path) is { } hit)
                    return Task.FromResult(hit);

                return DecodeAsync(source, maxPixelSize, PixelFormats.Bgr24, (bitmap, width, height, usedFallback) =>
                {
                    // Keep the original display dimensions in the same atomic JPEG file via a COM (0xFF 0xFE) segment.
                    string comment = FormattableString.Invariant($"{width}x{height}");
                    byte[] jpegBytes = WicImageCodec.EncodeJpeg(bitmap, ThumbnailQuality, comment);
                    CacheFiles.WriteBytes(jpegBytes, path, token);
                    return new ThumbnailResult(path, width, height, usedFallback);
                }, token);
            }, ct);
        }, ct);

    public Task<ThumbnailResult> GetOrCreateThumbnailAndWarmupAsync(
        string originalPath,
        int maxPixelSize = 320,
        int compatibleJpegQuality = 92,
        CancellationToken ct = default)
    {
        if (!AppConstants.IsHeicFile(originalPath))
            return GetOrCreateThumbnailAsync(originalPath, maxPixelSize, ct);

        return Task.Run(() =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixelSize);
            var source = GetSource(originalPath);
            string thumbHash = CacheKey(source, maxPixelSize, ThumbnailQuality);
            string thumbPath = Path.Combine(_cacheRootDirectory, "thumbs", thumbHash + ".jpg");
            int quality = Math.Clamp(compatibleJpegQuality, 60, 100);
            string compatiblePath = GetCompatibleFilePath(source, quality);

            return SharedRequest<ThumbnailResult>.RunAsync(thumbPath, async token =>
            {
                CacheFiles.EnsureDirectories(_cacheRootDirectory);
                if (ReadThumbnail(thumbPath) is { } hit)
                    return hit;

                bool needsWarmup = !CacheFiles.TryTouch(compatiblePath);
                bool holdsWarmupSlot = false;
                try
                {
                    var ((thumbResult, fullResFallbackBitmap), acquiredWarmupSlot) = await DecodeForThumbnailAsync(
                        source,
                        maxPixelSize,
                        keepFullResForFallbackWarmup: needsWarmup,
                        (thumbBitmap, width, height, usedFallback, fullResBitmap) =>
                        {
                            string comment = FormattableString.Invariant($"{width}x{height}");
                            byte[] jpegBytes = WicImageCodec.EncodeJpeg(thumbBitmap, ThumbnailQuality, comment);
                            CacheFiles.WriteBytes(jpegBytes, thumbPath, token);
                            return (new ThumbnailResult(thumbPath, width, height, usedFallback), fullResBitmap);
                        },
                        token).ConfigureAwait(false);
                    holdsWarmupSlot = acquiredWarmupSlot;

                    // Only when no embedded 'thmb' was available and a full-resolution fallback decode was
                    // forced do we reuse that bitmap to warm up the compatible JPEG cache. Holding
                    // FullResWarmupSlots caps concurrent full-res bitmaps in memory after DecodeSlots exits,
                    // while avoiding any lock-ordering deadlock with concurrent EnsureCompatibleFileAsync calls.
                    if (fullResFallbackBitmap is not null && !CacheFiles.TryTouch(compatiblePath))
                    {
                        await TryWarmupCompatibleFileAsync(compatiblePath, fullResFallbackBitmap, quality, token)
                            .ConfigureAwait(false);
                    }

                    return thumbResult;
                }
                finally
                {
                    if (holdsWarmupSlot)
                        FullResWarmupSlots.Release();
                }
            }, ct);
        }, ct);
    }

    public Task<string> EnsureCompatibleFileAsync(
        string originalPath,
        int jpegQuality = 92,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            var source = GetSource(originalPath);
            if (!AppConstants.IsHeicFile(originalPath))
                return Task.FromResult(originalPath);

            int quality = Math.Clamp(jpegQuality, 60, 100);
            string path = GetCompatibleFilePath(source, quality);
            return SharedRequest<string>.RunAsync(path, token =>
            {
                CacheFiles.EnsureDirectories(_cacheRootDirectory);
                if (CacheFiles.TryTouch(path))
                    return Task.FromResult(path);

                return DecodeAsync(source, null, PixelFormats.Bgr24, (bitmap, _, _, _) =>
                {
                    byte[] jpegBytes = WicImageCodec.EncodeJpeg(bitmap, quality);
                    CacheFiles.WriteBytes(jpegBytes, path, token);
                    return path;
                }, token);
            }, ct);
        }, ct);

    public Task<byte[]> RenderClipboardPngBytesAsync(
        string originalPath,
        CancellationToken ct = default)
        => Task.Run(() => DecodeAsync(GetSource(originalPath), null, PixelFormats.Bgra32,
            (bitmap, _, _, _) => WicImageCodec.EncodePng(bitmap), ct), ct);

    public Task PurgeExpiredCacheAsync(
        long maxBytes,
        TimeSpan ttl,
        CancellationToken ct = default)
        => Task.Run(() => CacheFiles.Purge(_cacheRootDirectory, maxBytes, ttl, ct), ct);

    internal string GetCompatibleFilePath(FileInfo source, int quality)
    {
        string hash = CacheKey(source, 0, quality);
        string name = SanitizeCompatibleStem(Path.GetFileNameWithoutExtension(source.Name), MaxCompatibleFileNameStemLength);
        return Path.Combine(_cacheRootDirectory, "converted", hash, $"{name}.jpg");
    }

    internal static string SanitizeCompatibleStem(string rawStem, int maxLength = MaxCompatibleFileNameStemLength)
    {
        if (string.IsNullOrEmpty(rawStem))
            return "image";

        char[] invalid = Path.GetInvalidFileNameChars();
        StringBuilder? sb = null;
        for (int i = 0; i < rawStem.Length; i++)
        {
            char c = rawStem[i];
            bool isInvalid = c < 0x20 || Array.IndexOf(invalid, c) >= 0;
            if (isInvalid)
            {
                sb ??= new StringBuilder(rawStem, 0, i, rawStem.Length);
                sb.Append('_');
            }
            else if (sb is not null)
            {
                sb.Append(c);
            }
        }

        string cleaned = (sb is null ? rawStem : sb.ToString()).Trim();
        if (cleaned.Length == 0 || cleaned.All(c => c == '.'))
            return "image";

        cleaned = TruncateStem(cleaned, maxLength).TrimEnd();
        if (cleaned.Length == 0 || cleaned.All(c => c == '.'))
            return "image";

        if (ReservedWindowsDeviceNames.Contains(cleaned))
            cleaned = "_" + cleaned;

        return cleaned;
    }

    internal static string TruncateStem(string name, int maxLength)
    {
        if (name.Length <= maxLength)
            return name;

        int cut = char.IsHighSurrogate(name[maxLength - 1]) ? maxLength - 1 : maxLength;
        return name[..cut];
    }

    private static async Task TryWarmupCompatibleFileAsync(
        string compatiblePath,
        BitmapSource fullResBitmap,
        int quality,
        CancellationToken ct)
    {
        try
        {
            await SharedRequest<string>.RunAsync(compatiblePath, token =>
            {
                if (CacheFiles.TryTouch(compatiblePath))
                    return Task.FromResult(compatiblePath);

                token.ThrowIfCancellationRequested();
                byte[] jpegBytes = WicImageCodec.EncodeJpeg(fullResBitmap, quality);
                CacheFiles.WriteBytes(jpegBytes, compatiblePath, token);
                return Task.FromResult(compatiblePath);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The thumbnail has already been written; ignore warmup cancellation.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or FileFormatException or COMException or NotSupportedException or ArgumentException)
        {
            // Warmup failure must never prevent returning the already-generated thumbnail.
        }
    }

    private static FileInfo GetSource(string path)
    {
        var source = new FileInfo(path);
        if (!source.Exists)
            throw new FileNotFoundException("Image file not found.", path);
        return source;
    }

    private static string CacheKey(FileInfo source, int size, int quality)
    {
        string path = OperatingSystem.IsWindows() ? source.FullName.ToUpperInvariant() : source.FullName;
        string key = FormattableString.Invariant($"{path}|{source.Length}|{source.LastWriteTimeUtc.Ticks}|{size}|{quality}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    private static ThumbnailResult? ReadThumbnail(string path)
    {
        if (!CacheFiles.TryTouch(path))
            return null;

        if (JpegMetadataCodec.TryReadDimensions(path, out int width, out int height))
            return new ThumbnailResult(path, width, height, false);

        return null;
    }

    private async Task<T> DecodeAsync<T>(
        FileInfo source,
        int? maxPixelSize,
        PixelFormat targetFormat,
        Func<BitmapSource, int, int, bool, T> render,
        CancellationToken ct)
    {
        await DecodeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var input = source.OpenRead();
            bool isHeic = AppConstants.IsHeicFile(source.FullName);
            bool isJpeg = source.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                       || source.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

            BitmapSource bitmap;
            int width;
            int height;
            bool usedFallback;

            if (isHeic && _forceHeicFallbackDecoder)
            {
                (bitmap, width, height) = await HeicFallbackDecoder.DecodeAsync(
                    input, maxPixelSize, targetFormat, ct).ConfigureAwait(false);
                usedFallback = true;
            }
            else
            {
                try
                {
                    (bitmap, width, height) = WicImageCodec.Decode(input, isHeic, isJpeg, maxPixelSize, targetFormat, ct);
                    usedFallback = false;
                }
                catch (Exception ex) when (IsWicDecodeFailure(ex))
                {
                    if (isHeic)
                    {
                        // Windows WIC could not decode HEIC/HEIF (e.g. missing Store HEIF/HEVC extension): fall back to Openize.HEIC.
                        (bitmap, width, height) = await HeicFallbackDecoder.DecodeAsync(
                            input, maxPixelSize, targetFormat, ct).ConfigureAwait(false);
                        usedFallback = true;
                    }
                    else
                    {
                        throw new InvalidDataException("Cannot decode image.", ex);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            return render(bitmap, width, height, usedFallback);
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    private async Task<(T Result, bool AcquiredWarmupSlot)> DecodeForThumbnailAsync<T>(
        FileInfo source,
        int maxPixelSize,
        bool keepFullResForFallbackWarmup,
        Func<BitmapSource, int, int, bool, BitmapSource?, T> render,
        CancellationToken ct)
    {
        await DecodeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var input = source.OpenRead();
            bool isHeic = AppConstants.IsHeicFile(source.FullName);
            bool isJpeg = source.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                       || source.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

            BitmapSource thumbBitmap;
            BitmapSource? fullResFallbackBitmap = null;
            bool acquiredWarmupSlot = false;
            int width;
            int height;
            bool usedFallback;

            if (isHeic && _forceHeicFallbackDecoder)
            {
                (thumbBitmap, fullResFallbackBitmap, width, height, acquiredWarmupSlot) =
                    await DecodeHeicFallbackForThumbnailAsync(
                        input, maxPixelSize, keepFullResForFallbackWarmup, ct).ConfigureAwait(false);
                usedFallback = true;
            }
            else
            {
                try
                {
                    (thumbBitmap, width, height) = WicImageCodec.Decode(
                        input, isHeic, isJpeg, maxPixelSize, PixelFormats.Bgr24, ct);
                    usedFallback = false;
                }
                catch (Exception ex) when (IsWicDecodeFailure(ex))
                {
                    if (isHeic)
                    {
                        (thumbBitmap, fullResFallbackBitmap, width, height, acquiredWarmupSlot) =
                            await DecodeHeicFallbackForThumbnailAsync(
                                input, maxPixelSize, keepFullResForFallbackWarmup, ct).ConfigureAwait(false);
                        usedFallback = true;
                    }
                    else
                    {
                        throw new InvalidDataException("Cannot decode image.", ex);
                    }
                }
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                T rendered = render(thumbBitmap, width, height, usedFallback, fullResFallbackBitmap);
                return (rendered, acquiredWarmupSlot);
            }
            catch
            {
                if (acquiredWarmupSlot)
                    FullResWarmupSlots.Release();
                throw;
            }
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    private static async Task<(BitmapSource ThumbBitmap, BitmapSource? FullResBitmap, int Width, int Height, bool AcquiredWarmupSlot)> DecodeHeicFallbackForThumbnailAsync(
        Stream input,
        int maxPixelSize,
        bool keepFullResForFallbackWarmup,
        CancellationToken ct)
    {
        bool acquiredWarmupSlot = false;
        Func<bool>? tryAcquire = keepFullResForFallbackWarmup
            ? () =>
            {
                if (FullResWarmupSlots.Wait(0))
                {
                    acquiredWarmupSlot = true;
                    return true;
                }
                return false;
            }
            : null;
        Action? release = keepFullResForFallbackWarmup
            ? () =>
            {
                if (acquiredWarmupSlot)
                {
                    acquiredWarmupSlot = false;
                    FullResWarmupSlots.Release();
                }
            }
            : null;

        var (thumbBitmap, fullResBitmap, width, height, _) = await HeicFallbackDecoder.DecodeForThumbnailAsync(
            input,
            maxPixelSize,
            PixelFormats.Bgr24,
            tryAcquire,
            release,
            ct).ConfigureAwait(false);

        return (thumbBitmap, fullResBitmap, width, height, acquiredWarmupSlot);
    }

    private static bool IsWicDecodeFailure(Exception ex)
        => ex is FileFormatException or NotSupportedException or COMException or ArgumentException;
}
