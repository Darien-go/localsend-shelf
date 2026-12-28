using LocalSendShelf.Core.Constants;

namespace LocalSendShelf.Core.Models;

public enum ShelfItemStatus
{
    Pending,
    Decoding,
    Ready,
    Failed
}

public enum ShellPreviewKind
{
    None,
    Thumbnail,
    Icon
}

public enum ShelfFileCategory
{
    All,
    Image,
    Video,
    Document,
    Other
}

public sealed record ShellPreviewResult(
    string PreviewPath,
    ShellPreviewKind Kind);

public sealed record FileMediaMetadata(
    TimeSpan? Duration = null,
    int? PageCount = null,
    int? VideoWidth = null,
    int? VideoHeight = null)
{
    public bool HasAny => Duration.HasValue || PageCount.HasValue || (VideoWidth > 0 && VideoHeight > 0);
}

public sealed record ShelfItem
{
    public required string Id { get; init; }
    public required string BatchId { get; init; }
    public required string OriginalPath { get; init; }
    public required string FileName { get; init; }
    public required string Extension { get; init; }
    public required long FileSizeBytes { get; init; }
    public required DateTimeOffset ArrivedAt { get; init; }
    public long FileLastWriteUtcTicks { get; init; }
    public string? FileIdentityKey { get; init; }

    public bool IsHeic => Extension.Equals(".heic", StringComparison.OrdinalIgnoreCase)
                       || Extension.Equals(".heif", StringComparison.OrdinalIgnoreCase);

    public bool IsImage => AppConstants.IsSupportedImageExtension(Extension);
    public ShelfFileCategory Category => AppConstants.GetFileCategory(Extension);

    public bool IsPinned { get; init; }
    public ShelfItemStatus Status { get; init; } = ShelfItemStatus.Pending;
    public string? ThumbnailPath { get; init; }
    public string? CompatibleFilePath { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public TimeSpan? MediaDuration { get; init; }
    public int? DocumentPageCount { get; init; }
    public string? LivePhotoVideoPath { get; init; }
    public long LivePhotoVideoSizeBytes { get; init; }
    public long LivePhotoVideoLastWriteUtcTicks { get; init; }
    public string? LivePhotoVideoIdentityKey { get; init; }
    public bool IsLivePhoto => !string.IsNullOrWhiteSpace(LivePhotoVideoPath);
    public string? ErrorMessage { get; init; }
}

public sealed record ShelfBatch
{
    public required string BatchId { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LastUpdatedAt { get; init; }
    public required IReadOnlyList<ShelfItem> Items { get; init; }
}

public sealed record AppSettings
{
    public string? WatchDirectory { get; init; }
    public bool AutoPopupOnArrival { get; init; } = true;
    public bool SuppressPopupInFullscreen { get; init; } = true;
    public int AutoHideSeconds { get; init; } = 8;
    public int BatchWindowSeconds { get; init; } = 4;
    public int HeicJpegQuality { get; init; } = 92;
    public long MaxCacheSizeBytes { get; init; } = 512L * 1024 * 1024;
    public int CacheTtlHours { get; init; } = 24;
    public bool LaunchAtStartup { get; init; } = false;
    public string UiLanguage { get; init; } = "auto";
    public bool IncludeNonImageFiles { get; init; } = true;
    public bool GroupLivePhotos { get; init; } = true;

    // View-only auto-dismiss from Shelf panel (NEVER deletes or moves original files)
    public bool EnableAutoDismissFromShelf { get; init; } = true;
    public int AutoDismissAfterMinutes { get; init; } = 360;

    // B-tier original file auto-recycle policy (OFF by default, requires explicit user confirmation)
    public bool EnableAutoRecycleOriginals { get; init; } = false;
    public bool AutoRecycleConfirmedByUser { get; init; } = false;
    public string? AutoRecycleAuthorizedDirectory { get; init; }
    public int AutoRecycleAfterHours { get; init; } = 24;
}

public sealed record LocalSendDirectoryProbeResult(
    string? DetectedPath,
    string SourceDescription,
    bool DirectoryExists);

public sealed record ThumbnailResult(
    string ThumbnailPath,
    int OriginalWidth,
    int OriginalHeight,
    bool UsedFallbackDecoder);

public sealed class FileArrivedEventArgs(string filePath, long fileSizeBytes, DateTimeOffset arrivedAt) : EventArgs
{
    public string FilePath { get; } = filePath;
    public long FileSizeBytes { get; } = fileSizeBytes;
    public DateTimeOffset ArrivedAt { get; } = arrivedAt;
}
