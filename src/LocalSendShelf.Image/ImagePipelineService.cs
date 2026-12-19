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
    private static readonly SemaphoreSlim DecodeSlots = new(Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2)));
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
            string hash = CacheKey(source, 0, quality);
            string name = Path.GetFileNameWithoutExtension(source.Name);
            if (name.Length > 200)
                name = name[..(char.IsHighSurrogate(name[199]) ? 199 : 200)];
            string path = Path.Combine(_cacheRootDirectory, "converted", $"{name}_{hash}.jpg");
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
                (bitmap, width, height) = HeicFallbackDecoder.Decode(input, maxPixelSize, targetFormat, ct);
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
                        (bitmap, width, height) = HeicFallbackDecoder.Decode(input, maxPixelSize, targetFormat, ct);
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

    private static bool IsWicDecodeFailure(Exception ex)
        => ex is FileFormatException or NotSupportedException or COMException or ArgumentException;
}
