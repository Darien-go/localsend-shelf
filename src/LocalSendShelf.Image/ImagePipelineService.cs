using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.Image;

public sealed class ImagePipelineService : IImagePipelineService
{
    private readonly string _cacheRootDirectory;

    public ImagePipelineService()
        : this(AppConstants.GetDefaultCacheDirectory())
    {
    }

    public ImagePipelineService(string cacheRootDirectory)
    {
        _cacheRootDirectory = cacheRootDirectory;
    }

    public Task<ThumbnailResult> GetOrCreateThumbnailAsync(
        string originalPath,
        int maxPixelSize = 320,
        CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by Image Agent.");

    public Task<string> EnsureCompatibleFileAsync(
        string originalPath,
        int jpegQuality = 92,
        CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by Image Agent.");

    public Task<byte[]> RenderClipboardPngBytesAsync(
        string originalPath,
        CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by Image Agent.");

    public Task PurgeExpiredCacheAsync(
        long maxBytes,
        TimeSpan ttl,
        CancellationToken ct = default)
        => throw new NotImplementedException("To be implemented by Image Agent.");
}
