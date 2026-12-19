using LocalSendShelf.Core.Models;

namespace LocalSendShelf.Core.Abstractions;

public interface IImagePipelineService
{
    /// <summary>Generate or return a cached thumbnail (EXIF auto-oriented + sRGB).</summary>
    Task<ThumbnailResult> GetOrCreateThumbnailAsync(
        string originalPath,
        int maxPixelSize = 320,
        CancellationToken ct = default);

    /// <summary>
    /// Return a target-app-compatible image path for drag-and-drop or direct file consumption.
    /// Non-HEIC images return originalPath directly; HEIC images return a cached sRGB JPEG path.
    /// </summary>
    Task<string> EnsureCompatibleFileAsync(
        string originalPath,
        int jpegQuality = 92,
        CancellationToken ct = default);

    /// <summary>Render an auto-oriented sRGB PNG byte array suitable for clipboard paste.</summary>
    Task<byte[]> RenderClipboardPngBytesAsync(
        string originalPath,
        CancellationToken ct = default);

    /// <summary>Evict expired or over-quota files inside Shelf's internal cache directory (LRU/TTL).</summary>
    Task PurgeExpiredCacheAsync(
        long maxBytes,
        TimeSpan ttl,
        CancellationToken ct = default);
}
