using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.UI;

internal enum CardPreviewKind
{
    Photo,
    Thumbnail,
    Icon,
    Badge
}

internal sealed record PersistedShelfEntry(
    string OriginalPath,
    long FileSizeBytes,
    DateTimeOffset ArrivedAt,
    bool IsPinned,
    bool DismissedFromShelf = false,
    long FileLastWriteUtcTicks = 0,
    string? FileIdentityKey = null,
    string? LivePhotoVideoPath = null,
    long LivePhotoVideoSizeBytes = 0,
    long LivePhotoVideoLastWriteUtcTicks = 0,
    string? LivePhotoVideoIdentityKey = null,
    bool LivePhotoSplit = false)
{
    public static PersistedShelfEntry FromItem(ShelfItem item, bool dismissed, bool livePhotoSplit = false) =>
        new(item.OriginalPath, item.FileSizeBytes, item.ArrivedAt, item.IsPinned,
            dismissed, item.FileLastWriteUtcTicks, item.FileIdentityKey,
            item.LivePhotoVideoPath, item.LivePhotoVideoSizeBytes,
            item.LivePhotoVideoLastWriteUtcTicks, item.LivePhotoVideoIdentityKey,
            livePhotoSplit);

    public ShelfItem ToItem(string batchId) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        BatchId = batchId,
        OriginalPath = OriginalPath,
        Extension = Path.GetExtension(OriginalPath).ToLowerInvariant(),
        FileName = Path.GetFileName(OriginalPath),
        ArrivedAt = ArrivedAt,
        FileSizeBytes = FileSizeBytes,
        IsPinned = IsPinned,
        FileLastWriteUtcTicks = FileLastWriteUtcTicks,
        FileIdentityKey = FileIdentityKey,
        LivePhotoVideoPath = LivePhotoVideoPath,
        LivePhotoVideoSizeBytes = LivePhotoVideoSizeBytes,
        LivePhotoVideoLastWriteUtcTicks = LivePhotoVideoLastWriteUtcTicks,
        LivePhotoVideoIdentityKey = LivePhotoVideoIdentityKey
    };
}

// 2-column virtualized row for a compact, balanced bottom-right shelf.
internal sealed record PhotoRow(PhotoViewModel Col0, PhotoViewModel? Col1);

internal sealed class ShelfBatchViewModel(DateTimeOffset started) : INotifyPropertyChanged
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset _started = started;
    private IReadOnlyList<PhotoViewModel>? _visiblePhotos;
    private ShelfFileCategory _activeFilter = ShelfFileCategory.All;

    public DateTimeOffset LastArrival { get; set; } = started;
    public List<PhotoViewModel> Photos { get; } = [];
    public IReadOnlyList<PhotoViewModel> VisiblePhotos => _visiblePhotos ?? Photos;
    private bool IsFiltered => _activeFilter != ShelfFileCategory.All;

    public void ApplyFilter(ShelfFileCategory filter)
    {
        _activeFilter = filter;
        _visiblePhotos = filter == ShelfFileCategory.All
            ? null
            : Photos.Where(p => p.Item.Category == filter).ToList();
    }

    public string Caption
    {
        get
        {
            var visible = VisiblePhotos;
            bool allImages = visible.Count > 0 && visible.All(p => p.Item.IsImage);
            string time = _started.LocalDateTime.ToString("HH:mm");
            return allImages
                ? UiStrings.T($"{time} · {visible.Count} 张", $"{time} · {visible.Count} {(visible.Count == 1 ? "photo" : "photos")}")
                : UiStrings.T($"{time} · {visible.Count} 项", $"{time} · {visible.Count} {(visible.Count == 1 ? "item" : "items")}");
        }
    }

    public bool CanDragAll => VisiblePhotos.Count >= 2;
    public string DragLabel => UiStrings.T($"拖出本轮全部 ({VisiblePhotos.Count})", $"Drag all ({VisiblePhotos.Count})");
    public string DragAllTooltip => IsFiltered
        ? UiStrings.T("按住拖动即可一次性拖出本轮当前筛选的可见文件", "Hold and drag to drop currently filtered visible items in this batch")
        : UiStrings.T("按住拖动即可一次性拖出本轮全部文件", "Hold and drag to drop all items in this batch");
    public string RemoveLabel => UiStrings.T("移出", "Remove");
    public string RemoveTooltip => IsFiltered
        ? UiStrings.T("仅从面板移出本轮当前筛选的可见文件，保留电脑原文件", "Remove currently filtered visible items in this batch from shelf (keep files)")
        : UiStrings.T("仅从面板移出本轮，保留电脑原文件", "Remove batch from shelf (keep files)");
    public string RecycleLabel => UiStrings.T("回收站", "Recycle");
    public string RecycleTooltip => IsFiltered
        ? UiStrings.T("将本轮当前筛选的可见原文件移入 Windows 回收站", "Move currently filtered visible items in this batch to Recycle Bin")
        : UiStrings.T("将本轮原文件移入 Windows 回收站", "Move batch files to Recycle Bin");

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new(null));
}

internal sealed class PhotoViewModel : INotifyPropertyChanged
{
    private static readonly Brush LiveTagBrush = FreezeBrush("#FF5EEAD4");
    private static readonly Brush NeutralTagBrush = FreezeBrush("#FFE5E7EB");
    private static readonly Brush VideoTagBrush = FreezeBrush("#FFA78BFA");
    private static readonly Brush PdfTagBrush = FreezeBrush("#FFF87171");
    private static readonly Brush DocumentTagBrush = FreezeBrush("#FF60A5FA");
    private static readonly Brush ArchiveTagBrush = FreezeBrush("#FFFBBF24");
    private static readonly Brush OtherTagBrush = FreezeBrush("#FF9CA3AF");

    private int _copiedVersion;

    public PhotoViewModel(ShelfBatchViewModel batch, PersistedShelfEntry file)
    {
        Batch = batch;
        Item = file.ToItem(batch.Id);
        PreviewKind = Item.IsImage ? CardPreviewKind.Photo : CardPreviewKind.Badge;
        IsLivePhotoSplit = file.LivePhotoSplit;
    }

    public ShelfBatchViewModel Batch { get; }
    public ShelfItem Item { get; private set; }
    public BitmapImage? Preview { get; private set; }
    public CardPreviewKind PreviewKind { get; private set; }
    public bool JustCopied { get; private set; }
    public bool IsLivePhotoSplit { get; private set; }

    public bool IsNonImage => !Item.IsImage;
    public bool IsVideo => IsVideoExtension(Item.Extension);
    public bool CanOpenPreview => AppConstants.IsSafeToOpenWithDefaultApp(Item.OriginalPath);

    public bool ShowFullBleedPreview => Preview != null
        && (PreviewKind == CardPreviewKind.Photo || PreviewKind == CardPreviewKind.Thumbnail);

    public bool ShowIconPreview => Preview != null && PreviewKind == CardPreviewKind.Icon;
    public bool ShowFileBadge => !Item.IsImage && PreviewKind == CardPreviewKind.Badge;
    public bool ShowVideoPlayOverlay => PreviewKind == CardPreviewKind.Thumbnail && Preview != null && IsVideo;
    public bool ShowPlaceholder => Item.IsImage && Item.Status != ShelfItemStatus.Ready;

    // Show top-left format badge for Live Photos, HEIC photos, or full-bleed non-image thumbnails.
    public bool ShowTopLeftFormatTag => Item.IsLivePhoto || Item.IsHeic || PreviewKind == CardPreviewKind.Thumbnail;
    public string TopLeftTagText => Item.IsLivePhoto ? "LIVE" : Item.IsHeic ? "HEIC" : ExtensionBadge;
    public Brush TopLeftTagForeground => Item.IsLivePhoto
        ? LiveTagBrush
        : ResolveFormatTagBrush(Item.IsHeic, Item.Extension);
    public Brush ExtensionBadgeForeground => ResolveFormatTagBrush(isHeic: false, Item.Extension);

    public string? MediaBadgeText
    {
        get
        {
            if (IsVideo && Item.MediaDuration is { } duration && duration > TimeSpan.Zero)
            {
                return duration >= TimeSpan.FromHours(1)
                    ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
                    : $"{duration.Minutes}:{duration.Seconds:D2}";
            }

            if (AppConstants.IsPdfExtension(Item.Extension) && Item.DocumentPageCount is int pages && pages >= 1)
                return UiStrings.T($"{pages} 页", $"{pages}p");

            return null;
        }
    }

    public bool ShowMediaBadge => !string.IsNullOrEmpty(MediaBadgeText) && !JustCopied;

    public string ExtensionBadge
    {
        get
        {
            string ext = Item.Extension.TrimStart('.').Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(ext)) return "FILE";
            return ext.Length <= 6 ? ext : ext[..6];
        }
    }

    public string PlaceholderText => Item.Status == ShelfItemStatus.Failed
        ? UiStrings.T("无法预览", "No preview")
        : UiStrings.T("加载中…", "Loading…");

    public string Hint => Item.Status == ShelfItemStatus.Failed
        ? UiStrings.T("预览失败，右键可在文件夹中查看原图", "Preview failed — right-click to open folder")
        : (Item.ErrorMessage ?? Item.OriginalPath);

    public string MetaText => $"{FormatSize(Item.FileSizeBytes)} · {FormatTime(Item.ArrivedAt.LocalDateTime)}";
    public string CopyActionLabel => UiStrings.T("复制", "Copy");
    public string CopiedBadgeText => UiStrings.T("已复制", "Copied");
    public string CopyActionTooltip => Item.IsImage
        ? UiStrings.T("复制图片（也可直接单击卡片复制）", "Copy image (or click card)")
        : UiStrings.T("复制文件（也可直接单击卡片复制）", "Copy file (or click card)");
    public string PreviewTooltip => UiStrings.T("用默认应用打开预览", "Open with default app");
    public string PlayVideoTooltip => UiStrings.T("用默认播放器播放", "Play with default player");
    public string MenuCopyHeader => Item.IsImage
        ? UiStrings.T("复制图片（直接 Ctrl+V 粘贴）", "Copy image (Ctrl+V)")
        : UiStrings.T("复制文件（直接 Ctrl+V 粘贴）", "Copy file (Ctrl+V)");
    public string MenuOpenPreviewHeader => UiStrings.T("用默认应用打开", "Open with default app");
    public string MenuCopyLiveVideoHeader => UiStrings.T("复制实况视频 (.MOV)", "Copy Live Video (.MOV)");
    public string MenuPlayLiveVideoHeader => UiStrings.T("播放实况视频", "Play Live Video");
    public string MenuSplitLivePhotoHeader => UiStrings.T("展开为独立卡片", "Split Live Photo");
    public string MenuPinHeader => UiStrings.T("钉住 / 取消钉住", "Pin / Unpin");
    public string MenuRevealHeader => UiStrings.T("在文件夹中定位", "Show in Explorer");
    public string MenuRemoveHeader => UiStrings.T("仅从面板移出（保留原文件）", "Remove from shelf (keep file)");
    public string MenuRecycleHeader => UiStrings.T("移入 Windows 回收站", "Move to Recycle Bin");
    public string PinTooltip => UiStrings.T("钉住，防止定时移出或清理", "Pin to skip auto-dismiss & recycle");
    public string RemoveTooltip => UiStrings.T("仅移出面板，保留原文件", "Remove from shelf only");
    public string RecycleTooltip => UiStrings.T("移入 Windows 回收站", "Move to Recycle Bin");

    public event PropertyChangedEventHandler? PropertyChanged;

    internal static bool IsVideoExtension(string? extension) =>
        AppConstants.IsVideoExtension(extension);

    internal static string ResolveFormatTagHex(bool isHeic, string? extension)
    {
        if (isHeic) return "#E5E7EB";
        if (string.IsNullOrWhiteSpace(extension)) return "#9CA3AF";
        if (AppConstants.IsVideoExtension(extension)) return "#A78BFA";
        if (AppConstants.IsPdfExtension(extension)) return "#F87171";
        if (AppConstants.IsDocumentExtension(extension)) return "#60A5FA";
        if (AppConstants.IsArchiveExtension(extension)) return "#FBBF24";
        return "#9CA3AF";
    }

    private static Brush ResolveFormatTagBrush(bool isHeic, string? extension)
    {
        if (isHeic) return NeutralTagBrush;
        if (string.IsNullOrWhiteSpace(extension)) return OtherTagBrush;
        if (AppConstants.IsVideoExtension(extension)) return VideoTagBrush;
        if (AppConstants.IsPdfExtension(extension)) return PdfTagBrush;
        if (AppConstants.IsDocumentExtension(extension)) return DocumentTagBrush;
        if (AppConstants.IsArchiveExtension(extension)) return ArchiveTagBrush;
        return OtherTagBrush;
    }

    private static Brush FreezeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} MB"
    };

    internal static string FormatTime(DateTime local, DateTime? referenceToday = null)
    {
        var today = (referenceToday ?? DateTime.Today).Date;
        if (local.Date == today) return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today.AddDays(-1))
            return UiStrings.T($"昨天 {local:HH:mm}", $"Yest. {local:HH:mm}");
        return UiStrings.IsEnglish
            ? local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public void Refresh() => PropertyChanged?.Invoke(this, new(null));

    public void TogglePin()
    {
        Item = Item with { IsPinned = !Item.IsPinned };
        PropertyChanged?.Invoke(this, new(nameof(Item)));
    }

    public void ApplyMediaMetadata(FileMediaMetadata? metadata)
    {
        Item = Item with
        {
            MediaDuration = metadata?.Duration,
            DocumentPageCount = metadata?.PageCount
        };
        PropertyChanged?.Invoke(this, new(nameof(Item)));
        PropertyChanged?.Invoke(this, new(nameof(MediaBadgeText)));
        PropertyChanged?.Invoke(this, new(nameof(ShowMediaBadge)));
    }

    public void AttachLivePhotoVideo(
        string videoPath,
        long sizeBytes,
        long lastWriteUtcTicks,
        string? identityKey)
    {
        Item = Item with
        {
            LivePhotoVideoPath = videoPath,
            LivePhotoVideoSizeBytes = sizeBytes,
            LivePhotoVideoLastWriteUtcTicks = lastWriteUtcTicks,
            LivePhotoVideoIdentityKey = identityKey
        };
        PropertyChanged?.Invoke(this, new(null));
    }

    public void DetachLivePhotoVideo()
    {
        Item = Item with
        {
            LivePhotoVideoPath = null,
            LivePhotoVideoSizeBytes = 0,
            LivePhotoVideoLastWriteUtcTicks = 0,
            LivePhotoVideoIdentityKey = null
        };
        PropertyChanged?.Invoke(this, new(null));
    }

    public void MarkLivePhotoSplit() => IsLivePhotoSplit = true;

    public int BeginCopiedFeedback()
    {
        int version = ++_copiedVersion;
        if (!JustCopied)
        {
            JustCopied = true;
            PropertyChanged?.Invoke(this, new(nameof(JustCopied)));
            PropertyChanged?.Invoke(this, new(nameof(ShowMediaBadge)));
        }
        return version;
    }

    public void EndCopiedFeedback(int version)
    {
        if (version != _copiedVersion || !JustCopied)
            return;
        JustCopied = false;
        PropertyChanged?.Invoke(this, new(nameof(JustCopied)));
        PropertyChanged?.Invoke(this, new(nameof(ShowMediaBadge)));
    }

    public void SetJustCopied(bool copied)
    {
        _copiedVersion++;
        if (JustCopied == copied) return;
        JustCopied = copied;
        PropertyChanged?.Invoke(this, new(nameof(JustCopied)));
        PropertyChanged?.Invoke(this, new(nameof(ShowMediaBadge)));
    }

    public void SetPreview(ThumbnailResult? result, BitmapImage? preview)
    {
        Preview = preview;
        PreviewKind = CardPreviewKind.Photo;
        Item = Item with
        {
            Status = preview == null ? ShelfItemStatus.Failed : ShelfItemStatus.Ready,
            ErrorMessage = preview == null
                ? UiStrings.T("预览失败，右键可在文件夹中查看原图", "Preview failed — right-click to open folder")
                : null,
            ThumbnailPath = result?.ThumbnailPath,
            PixelWidth = result?.OriginalWidth ?? 0,
            PixelHeight = result?.OriginalHeight ?? 0
        };
        PropertyChanged?.Invoke(this, new(null));
    }

    public void SetFilePreview(
        string? thumbnailPath,
        BitmapImage? preview,
        ShellPreviewKind kind = ShellPreviewKind.None)
    {
        Preview = preview;
        PreviewKind = preview == null
            ? CardPreviewKind.Badge
            : kind == ShellPreviewKind.Thumbnail
                ? CardPreviewKind.Thumbnail
                : CardPreviewKind.Icon;
        Item = Item with
        {
            Status = ShelfItemStatus.Ready,
            ErrorMessage = null,
            ThumbnailPath = thumbnailPath
        };
        PropertyChanged?.Invoke(this, new(null));
    }

    // The decode worker and an early drag can request the same conversion simultaneously.
    private Task<string>? _conversion;
    public Task<string> CompatibleAsync(Func<string, Task<string>> convert)
    {
        if (!Item.IsHeic) return Task.FromResult(Item.OriginalPath);
        lock (this)
        {
            if (_conversion is not { IsCompleted: false } &&
                (_conversion is not { IsCompletedSuccessfully: true } || !File.Exists(_conversion.Result)))
                _conversion = convert(Item.OriginalPath);
            return _conversion;
        }
    }
}

internal enum SnapshotLoadStatus
{
    Missing,
    Loaded,
    Corrupt,
    IoError
}

internal sealed record SnapshotLoadResult(
    SnapshotLoadStatus Status,
    IReadOnlyList<PersistedShelfEntry> Entries,
    Exception? Error = null);

internal sealed class ShelfSession
{
    private readonly Dictionary<string, PhotoViewModel> _tracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ShelfBatchViewModel> _batches = [];
    private readonly HashSet<string> _splitLivePhotoStems = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<object> Rows { get; } = [];
    public ShelfFileCategory ActiveFilter { get; private set; } = ShelfFileCategory.All;
    public int Count => _tracked.Count;
    public int TotalCount => _tracked.Count;
    public int ImageCount { get; private set; }
    public int VideoCount { get; private set; }
    public int DocumentCount { get; private set; }
    public int OtherCount { get; private set; }

    public bool HasMultipleCategories
    {
        get
        {
            int distinct = (ImageCount > 0 ? 1 : 0)
                         + (VideoCount > 0 ? 1 : 0)
                         + (DocumentCount > 0 ? 1 : 0)
                         + (OtherCount > 0 ? 1 : 0);
            return distinct >= 2 || ActiveFilter != ShelfFileCategory.All;
        }
    }

    public IEnumerable<PhotoViewModel> Tracked => _tracked.Values;
    public bool Contains(PhotoViewModel photo) =>
        _tracked.GetValueOrDefault(photo.Item.OriginalPath) == photo;

    public void SetFilter(ShelfFileCategory category)
    {
        if (ActiveFilter == category) return;
        ActiveFilter = category;
        Rebuild();
    }

    internal static string GetLivePhotoStemKey(string filePath)
    {
        string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        if (!string.IsNullOrEmpty(dir))
        {
            try { dir = Path.GetFullPath(dir); }
            catch { }
            dir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        string stem = Path.GetFileNameWithoutExtension(filePath) ?? string.Empty;
        return $"{dir}|{stem}";
    }

    public List<PhotoViewModel> Add(
        IEnumerable<PersistedShelfEntry> files,
        int windowSeconds,
        bool groupLivePhotos = true) =>
        Add(files, windowSeconds, groupLivePhotos, out _, out _);

    public List<PhotoViewModel> Add(
        IEnumerable<PersistedShelfEntry> files,
        int windowSeconds,
        bool groupLivePhotos,
        out bool sessionMutated) =>
        Add(files, windowSeconds, groupLivePhotos, out sessionMutated, out _);

    public List<PhotoViewModel> Add(
        IEnumerable<PersistedShelfEntry> files,
        int windowSeconds,
        bool groupLivePhotos,
        out bool sessionMutated,
        out IReadOnlyList<PhotoViewModel> mutatedExisting)
    {
        var added = new List<PhotoViewModel>();
        var mutatedCards = new List<PhotoViewModel>();
        sessionMutated = false;

        var orderedFiles = files.OrderBy(f => f.ArrivedAt).ToList();
        foreach (var entry in orderedFiles)
        {
            if (entry.LivePhotoSplit)
                _splitLivePhotoStems.Add(GetLivePhotoStemKey(entry.OriginalPath));
        }

        foreach (var rawFile in orderedFiles)
        {
            var file = rawFile;
            string ext = Path.GetExtension(file.OriginalPath);
            string stemKey = GetLivePhotoStemKey(file.OriginalPath);

            // Handle incoming .MOV: check existing folded Live Photo owner first.
            if (AppConstants.IsLivePhotoCompanionExtension(ext))
            {
                var existingOwner = _tracked.Values.FirstOrDefault(p =>
                    p.Item.IsLivePhoto &&
                    (string.Equals(p.Item.LivePhotoVideoPath, file.OriginalPath, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(GetLivePhotoStemKey(p.Item.OriginalPath), stemKey, StringComparison.OrdinalIgnoreCase)));
                if (existingOwner != null)
                {
                    if (groupLivePhotos &&
                        !_splitLivePhotoStems.Contains(stemKey) &&
                        file.FileSizeBytes <= AppConstants.MaxLivePhotoCompanionSizeBytes)
                    {
                        if (file.IsPinned && !existingOwner.Item.IsPinned)
                            existingOwner.TogglePin();
                        existingOwner.AttachLivePhotoVideo(
                            file.OriginalPath,
                            file.FileSizeBytes,
                            file.FileLastWriteUtcTicks,
                            file.FileIdentityKey);
                        mutatedCards.Add(existingOwner);
                        sessionMutated = true;
                        continue;
                    }

                    // Companion grew beyond 30 MB (or grouping is disabled / stem marked split):
                    // detach from still and continue adding this .MOV as a standalone video card.
                    existingOwner.DetachLivePhotoVideo();
                    if (file.FileSizeBytes > AppConstants.MaxLivePhotoCompanionSizeBytes)
                    {
                        _splitLivePhotoStems.Add(stemKey);
                        existingOwner.MarkLivePhotoSplit();
                        file = file with { LivePhotoSplit = true };
                    }
                    sessionMutated = true;
                }
                else if (groupLivePhotos &&
                    file.FileSizeBytes <= AppConstants.MaxLivePhotoCompanionSizeBytes &&
                    !_splitLivePhotoStems.Contains(stemKey))
                {
                    // Pair incoming short .MOV with an already-tracked still photo.
                    var stillMatch = _tracked.Values.FirstOrDefault(p =>
                        !p.Item.IsLivePhoto &&
                        AppConstants.IsLivePhotoStillExtension(p.Item.Extension) &&
                        string.Equals(GetLivePhotoStemKey(p.Item.OriginalPath), stemKey, StringComparison.OrdinalIgnoreCase) &&
                        Math.Abs((p.Item.ArrivedAt - file.ArrivedAt).TotalSeconds) <= AppConstants.LivePhotoPairingWindowSeconds);

                    if (stillMatch != null)
                    {
                        if (_tracked.TryGetValue(file.OriginalPath, out var staleMov))
                        {
                            if (staleMov.Item.IsPinned && !stillMatch.Item.IsPinned)
                                stillMatch.TogglePin();
                            RemoveInternal(staleMov);
                        }
                        if (file.IsPinned && !stillMatch.Item.IsPinned)
                            stillMatch.TogglePin();

                        stillMatch.AttachLivePhotoVideo(
                            file.OriginalPath,
                            file.FileSizeBytes,
                            file.FileLastWriteUtcTicks,
                            file.FileIdentityKey);
                        mutatedCards.Add(stillMatch);
                        sessionMutated = true;
                        continue;
                    }
                }
            }

            // Pair incoming still photo with an already-tracked short .MOV card.
            if (groupLivePhotos &&
                AppConstants.IsLivePhotoStillExtension(ext) &&
                string.IsNullOrWhiteSpace(file.LivePhotoVideoPath) &&
                !_splitLivePhotoStems.Contains(stemKey))
            {
                var movMatch = _tracked.Values.FirstOrDefault(p =>
                    AppConstants.IsLivePhotoCompanionExtension(p.Item.Extension) &&
                    p.Item.FileSizeBytes <= AppConstants.MaxLivePhotoCompanionSizeBytes &&
                    string.Equals(GetLivePhotoStemKey(p.Item.OriginalPath), stemKey, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs((file.ArrivedAt - p.Item.ArrivedAt).TotalSeconds) <= AppConstants.LivePhotoPairingWindowSeconds);

                if (movMatch != null)
                {
                    file = file with
                    {
                        IsPinned = file.IsPinned || movMatch.Item.IsPinned,
                        LivePhotoVideoPath = movMatch.Item.OriginalPath,
                        LivePhotoVideoSizeBytes = movMatch.Item.FileSizeBytes,
                        LivePhotoVideoLastWriteUtcTicks = movMatch.Item.FileLastWriteUtcTicks,
                        LivePhotoVideoIdentityKey = movMatch.Item.FileIdentityKey
                    };
                    RemoveInternal(movMatch);
                    sessionMutated = true;
                }
            }

            bool pinned = false;
            if (_tracked.TryGetValue(file.OriginalPath, out var previous))
            {
                if (previous.Item.ArrivedAt >= file.ArrivedAt)
                {
                    if (file.IsPinned && !previous.Item.IsPinned)
                    {
                        previous.TogglePin();
                        mutatedCards.Add(previous);
                        sessionMutated = true;
                    }
                    continue;
                }
                pinned = previous.Item.IsPinned;
                if (previous.IsLivePhotoSplit && !file.LivePhotoSplit)
                    file = file with { LivePhotoSplit = true };
                if (previous.Item.IsLivePhoto &&
                    string.IsNullOrWhiteSpace(file.LivePhotoVideoPath) &&
                    groupLivePhotos &&
                    !_splitLivePhotoStems.Contains(stemKey))
                {
                    file = file with
                    {
                        LivePhotoVideoPath = previous.Item.LivePhotoVideoPath,
                        LivePhotoVideoSizeBytes = previous.Item.LivePhotoVideoSizeBytes,
                        LivePhotoVideoLastWriteUtcTicks = previous.Item.LivePhotoVideoLastWriteUtcTicks,
                        LivePhotoVideoIdentityKey = previous.Item.LivePhotoVideoIdentityKey
                    };
                }
                RemoveInternal(previous);
            }

            var batch = _batches.FirstOrDefault();
            if (batch == null || Math.Abs((file.ArrivedAt - batch.LastArrival).TotalSeconds) > windowSeconds)
            {
                batch = new(file.ArrivedAt);
                _batches.Insert(0, batch);
            }
            if (file.ArrivedAt > batch.LastArrival) batch.LastArrival = file.ArrivedAt;

            if (_splitLivePhotoStems.Contains(stemKey) && !file.LivePhotoSplit)
                file = file with { LivePhotoSplit = true };

            var photo = new PhotoViewModel(batch, file);
            if (pinned && !photo.Item.IsPinned) photo.TogglePin();
            batch.Photos.Add(photo);
            _tracked.Add(file.OriginalPath, photo);
            added.Add(photo);
            sessionMutated = true;
        }

        if (sessionMutated)
            Rebuild();

        mutatedExisting = mutatedCards.Where(Contains).Distinct().ToList();
        return added.Where(Contains).ToList();
    }

    public PhotoViewModel? PromoteSurvivingLivePhotoCompanion(PhotoViewModel foldedPhoto) =>
        SplitLivePhoto(foldedPhoto);

    public PhotoViewModel? SplitLivePhoto(PhotoViewModel photo)
    {
        if (!Contains(photo) || !photo.Item.IsLivePhoto || string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath))
            return null;

        _splitLivePhotoStems.Add(GetLivePhotoStemKey(photo.Item.OriginalPath));
        photo.MarkLivePhotoSplit();

        var movCard = DetachIntoStandaloneMov(photo, markSplit: true);
        Rebuild();
        return movCard;
    }

    public List<PhotoViewModel> SplitAllLivePhotos()
    {
        var created = new List<PhotoViewModel>();
        bool anyChanged = false;
        var folded = _tracked.Values
            .Where(p => p.Item.IsLivePhoto && !string.IsNullOrWhiteSpace(p.Item.LivePhotoVideoPath))
            .ToArray();

        foreach (var photo in folded)
        {
            if (!Contains(photo) || !photo.Item.IsLivePhoto) continue;
            var movCard = DetachIntoStandaloneMov(photo, markSplit: false);
            if (movCard != null)
                created.Add(movCard);
            anyChanged = true;
        }

        if (anyChanged)
            Rebuild();

        return created;
    }

    private PhotoViewModel? DetachIntoStandaloneMov(PhotoViewModel photo, bool markSplit)
    {
        string videoPath = photo.Item.LivePhotoVideoPath!;
        long videoSize = photo.Item.LivePhotoVideoSizeBytes;
        long videoTicks = photo.Item.LivePhotoVideoLastWriteUtcTicks;
        string? videoIdentity = photo.Item.LivePhotoVideoIdentityKey;

        if (videoSize <= 0 && File.Exists(videoPath))
        {
            try { videoSize = new FileInfo(videoPath).Length; }
            catch { }
        }

        photo.DetachLivePhotoVideo();

        if (_tracked.TryGetValue(videoPath, out var existingMov))
        {
            if (markSplit)
                existingMov.MarkLivePhotoSplit();
            return null;
        }

        var movEntry = new PersistedShelfEntry(
            videoPath,
            videoSize,
            photo.Item.ArrivedAt,
            photo.Item.IsPinned,
            DismissedFromShelf: false,
            FileLastWriteUtcTicks: videoTicks,
            FileIdentityKey: videoIdentity,
            LivePhotoSplit: markSplit || photo.IsLivePhotoSplit);

        var movCard = new PhotoViewModel(photo.Batch, movEntry);
        int index = photo.Batch.Photos.IndexOf(photo);
        photo.Batch.Photos.Insert(index >= 0 ? index + 1 : photo.Batch.Photos.Count, movCard);
        _tracked.Add(videoPath, movCard);
        return movCard;
    }

    public void Remove(IEnumerable<PhotoViewModel> photos)
    {
        bool removedAny = false;
        foreach (var photo in photos.Where(Contains).ToArray())
        {
            RemoveInternal(photo);
            removedAny = true;
        }
        if (removedAny)
            Rebuild();
    }

    private void RemoveInternal(PhotoViewModel photo)
    {
        _tracked.Remove(photo.Item.OriginalPath);
        photo.Batch.Photos.Remove(photo);
        if (photo.Batch.Photos.Count == 0)
            _batches.Remove(photo.Batch);
    }

    public void Clear()
    {
        _tracked.Clear();
        _batches.Clear();
        _splitLivePhotoStems.Clear();
        ActiveFilter = ShelfFileCategory.All;
        ImageCount = 0;
        VideoCount = 0;
        DocumentCount = 0;
        OtherCount = 0;
        Rows.Clear();
    }

    public void RefreshLocalization()
    {
        foreach (var batch in _batches)
            batch.Refresh();
        foreach (var photo in _tracked.Values)
            photo.Refresh();
    }

    public IReadOnlyList<PersistedShelfEntry> ExportSnapshot(
        IEnumerable<ShelfItem>? hiddenRecycleItems = null,
        IReadOnlySet<string>? excludedPaths = null)
    {
        var list = _tracked.Values
            .Where(p => excludedPaths == null || !excludedPaths.Contains(p.Item.OriginalPath))
            .OrderBy(p => p.Item.ArrivedAt)
            .Select(p => PersistedShelfEntry.FromItem(
                p.Item,
                dismissed: false,
                livePhotoSplit: p.IsLivePhotoSplit || _splitLivePhotoStems.Contains(GetLivePhotoStemKey(p.Item.OriginalPath))))
            .ToList();

        if (hiddenRecycleItems != null)
        {
            var visiblePaths = list
                .Select(e => e.OriginalPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in list)
            {
                if (!string.IsNullOrWhiteSpace(entry.LivePhotoVideoPath))
                    visiblePaths.Add(entry.LivePhotoVideoPath);
            }

            foreach (var item in hiddenRecycleItems)
            {
                if (excludedPaths != null && excludedPaths.Contains(item.OriginalPath))
                    continue;
                if (!visiblePaths.Contains(item.OriginalPath))
                {
                    list.Add(PersistedShelfEntry.FromItem(
                        item,
                        dismissed: true,
                        livePhotoSplit: _splitLivePhotoStems.Contains(GetLivePhotoStemKey(item.OriginalPath))));
                }
            }
        }
        return list;
    }

    public List<PhotoViewModel> FindExpiredForDismiss(TimeSpan maxAge, DateTimeOffset now) =>
        _tracked.Values
            .Where(p => !p.Item.IsPinned && (now - p.Item.ArrivedAt) >= maxAge)
            .ToList();

    public static SnapshotLoadResult LoadSnapshotFile(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length == 0)
            {
                Trace.TraceWarning("架子记录文件为空，将自动重置：{0}", filePath);
                return new(SnapshotLoadStatus.Corrupt, []);
            }

            var entries = JsonSerializer.Deserialize<List<PersistedShelfEntry>>(stream);
            if (entries == null)
            {
                Trace.TraceWarning("架子记录反序列化为空，将自动重置：{0}", filePath);
                return new(SnapshotLoadStatus.Corrupt, []);
            }

            return new(SnapshotLoadStatus.Loaded, entries);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(SnapshotLoadStatus.Missing, []);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            Trace.TraceWarning("架子记录格式损坏，将自动重置：{0}", ex);
            return new(SnapshotLoadStatus.Corrupt, [], ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("读取架子记录时发生临时 IO 错误：{0}", ex);
            return new(SnapshotLoadStatus.IoError, [], ex);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("读取架子记录失败：{0}", ex);
            return new(SnapshotLoadStatus.IoError, [], ex);
        }
    }

    public static string? BackupCorruptSnapshotFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            string backupPath = $"{filePath}.corrupt.{DateTime.Now:yyyyMMddHHmmss}";
            File.Move(filePath, backupPath, overwrite: true);
            return backupPath;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("备份损坏的架子记录失败：{0}", ex);
            return null;
        }
    }

    public static bool SaveSnapshotFile(string filePath, IReadOnlyList<PersistedShelfEntry> entries)
    {
        string tmp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
            using (var stream = new FileStream(
                tmp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.WriteThrough))
            {
                stream.Write(utf8Bytes, 0, utf8Bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, filePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("保存架子记录失败：{0}", ex);
            try { File.Delete(tmp); }
            catch (Exception cleanup) { Trace.TraceWarning("清理临时记录失败：{0}", cleanup.Message); }
            return false;
        }
    }

    private int GetCategoryCount(ShelfFileCategory category) => category switch
    {
        ShelfFileCategory.Image => ImageCount,
        ShelfFileCategory.Video => VideoCount,
        ShelfFileCategory.Document => DocumentCount,
        ShelfFileCategory.Other => OtherCount,
        _ => TotalCount
    };

    private void Rebuild()
    {
        int images = 0, videos = 0, documents = 0, others = 0;
        foreach (var photo in _tracked.Values)
        {
            switch (photo.Item.Category)
            {
                case ShelfFileCategory.Image: images++; break;
                case ShelfFileCategory.Video: videos++; break;
                case ShelfFileCategory.Document: documents++; break;
                default: others++; break;
            }
        }
        ImageCount = images;
        VideoCount = videos;
        DocumentCount = documents;
        OtherCount = others;

        if (ActiveFilter != ShelfFileCategory.All && GetCategoryCount(ActiveFilter) == 0)
            ActiveFilter = ShelfFileCategory.All;

        var desired = new List<object>();
        foreach (var batch in _batches)
        {
            batch.ApplyFilter(ActiveFilter);
            var visible = batch.VisiblePhotos;
            if (visible.Count == 0)
            {
                batch.Refresh();
                continue;
            }

            desired.Add(batch);
            for (int i = 0; i < visible.Count; i += 2)
            {
                desired.Add(new PhotoRow(
                    visible[i],
                    i + 1 < visible.Count ? visible[i + 1] : null));
            }
            batch.Refresh();
        }

        int min = Math.Min(Rows.Count, desired.Count);
        for (int i = 0; i < min; i++)
        {
            if (!Equals(Rows[i], desired[i]))
                Rows[i] = desired[i];
        }
        while (Rows.Count > desired.Count)
            Rows.RemoveAt(Rows.Count - 1);
        for (int i = min; i < desired.Count; i++)
            Rows.Add(desired[i]);
    }
}
