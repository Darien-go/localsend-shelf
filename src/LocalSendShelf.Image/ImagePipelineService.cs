using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using ImageMagick.Formats;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.Image;

public sealed class ImagePipelineService : IImagePipelineService
{
    private const int ThumbnailQuality = 82;
    private const long MaxDecodePixels = 100_000_000L; // 100 MP guard (easily allows 48MP iPhone photos, blocks image bombs)
    private static readonly SemaphoreSlim DecodeSlots = new(Math.Min(4, Math.Max(2, Environment.ProcessorCount / 2)));
    private readonly string _cacheRootDirectory;

    public ImagePipelineService()
        : this(AppConstants.GetDefaultCacheDirectory())
    {
    }

    public ImagePipelineService(string cacheRootDirectory)
    {
        _cacheRootDirectory = Path.GetFullPath(cacheRootDirectory);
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

                return DecodeAsync(source, maxPixelSize, (image, width, height) =>
                {
                    if (image.Width > maxPixelSize || image.Height > maxPixelSize)
                        image.Resize((uint)maxPixelSize, (uint)maxPixelSize);

                    // Keep the original dimensions in the same atomic file as the thumbnail.
                    image.Comment = FormattableString.Invariant($"{width}x{height}");
                    CacheFiles.WriteJpeg(image, path, ThumbnailQuality, token);
                    return new ThumbnailResult(path, width, height, false);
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

                return DecodeAsync(source, null, (image, _, _) =>
                {
                    CacheFiles.WriteJpeg(image, path, quality, token);
                    return path;
                }, token);
            }, ct);
        }, ct);

    public Task<byte[]> RenderClipboardPngBytesAsync(
        string originalPath,
        CancellationToken ct = default)
        => Task.Run(() => DecodeAsync(GetSource(originalPath), null,
            (image, _, _) => image.ToByteArray(MagickFormat.Png), ct), ct);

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

        try
        {
            using var header = new MagickImage();
            header.Ping(path);
            if (header.Comment?.Split('x') is [var w, var h] &&
                int.TryParse(w, out int width) && width > 0 &&
                int.TryParse(h, out int height) && height > 0)
                return new ThumbnailResult(path, width, height, false);
        }
        catch (Exception ex) when (ex is MagickException or FileNotFoundException)
        {
            // A damaged or concurrently evicted entry can be regenerated from the original.
        }
        return null;
    }

    private static async Task<T> DecodeAsync<T>(FileInfo source, int? size,
        Func<MagickImage, int, int, T> render, CancellationToken ct)
    {
        await DecodeSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var input = source.OpenRead();
            var settings = new MagickReadSettings { FrameCount = 1 };
            MagickImageInfo? original = null;
            try
            {
                original = new MagickImageInfo(input);
                input.Position = 0;
                long pixelCount = (long)original.Width * original.Height;
                if (pixelCount > MaxDecodePixels)
                    throw new InvalidDataException($"Image exceeds maximum safe pixel budget ({original.Width}x{original.Height}).");
            }
            catch (MagickException)
            {
                input.Position = 0;
                original = null;
            }
            if (size is int edge && source.Extension.ToLowerInvariant() is ".jpg" or ".jpeg")
            {
                settings.Defines = new JpegReadDefines { Size = new MagickGeometry((uint)edge, (uint)edge) };
            }

            using var image = new MagickImage(input, settings);
            ct.ThrowIfCancellationRequested();
            int width = checked((int)(original?.Width ?? image.Width));
            int height = checked((int)(original?.Height ?? image.Height));
            if (image.Orientation is OrientationType.LeftTop or OrientationType.RightTop
                or OrientationType.RightBottom or OrientationType.LeftBottom)
                (width, height) = (height, width);

            image.AutoOrient();
            NormalizeColor(image);
            ct.ThrowIfCancellationRequested();
            return render(image, width, height);
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    private static void NormalizeColor(MagickImage image)
    {
        try
        {
            image.TransformColorSpace(ColorProfiles.SRGB);
        }
        catch (MagickException)
        {
            // A malformed ICC profile cannot guide the conversion. Use the pixel colorspace.
            image.RemoveProfile("icc");
        }

        image.ColorSpace = ColorSpace.sRGB;
        image.Strip();
        image.SetProfile(ColorProfiles.SRGB);
    }
}
