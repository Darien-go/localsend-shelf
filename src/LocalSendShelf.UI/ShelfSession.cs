using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    string? FileIdentityKey = null)
{
    public static PersistedShelfEntry FromItem(ShelfItem item, bool dismissed) =>
        new(item.OriginalPath, item.FileSizeBytes, item.ArrivedAt, item.IsPinned,
            dismissed, item.FileLastWriteUtcTicks, item.FileIdentityKey);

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
        FileIdentityKey = FileIdentityKey
    };
}

// 2-column virtualized row for a compact, balanced bottom-right shelf.
internal sealed record PhotoRow(PhotoViewModel Col0, PhotoViewModel? Col1);

internal sealed class ShelfBatchViewModel(DateTimeOffset started) : INotifyPropertyChanged
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset _started = started;
    public DateTimeOffset LastArrival { get; set; } = started;
    public List<PhotoViewModel> Photos { get; } = [];

    public string Caption
    {
        get
        {
            bool allImages = Photos.Count > 0 && Photos.All(p => p.Item.IsImage);
            string time = _started.LocalDateTime.ToString("HH:mm");
            return allImages
                ? UiStrings.T($"{time} · {Photos.Count} 张", $"{time} · {Photos.Count} {(Photos.Count == 1 ? "photo" : "photos")}")
                : UiStrings.T($"{time} · {Photos.Count} 项", $"{time} · {Photos.Count} {(Photos.Count == 1 ? "item" : "items")}");
        }
    }

    public bool CanDragAll => Photos.Count >= 2;
    public string DragLabel => UiStrings.T($"拖出本轮全部 ({Photos.Count})", $"Drag all ({Photos.Count})");
    public string DragAllTooltip => UiStrings.T("按住拖动即可一次性拖出本轮全部文件", "Hold and drag to drop all items in this batch");
    public string RemoveLabel => UiStrings.T("移出", "Remove");
    public string RemoveTooltip => UiStrings.T("仅从面板移出本轮，保留电脑原文件", "Remove batch from shelf (keep files)");
    public string RecycleLabel => UiStrings.T("回收站", "Recycle");
    public string RecycleTooltip => UiStrings.T("将本轮原文件移入 Windows 回收站", "Move batch files to Recycle Bin");

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new(null));
}

internal sealed class PhotoViewModel : INotifyPropertyChanged
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v"
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".txt", ".md", ".rtf", ".csv", ".pages", ".numbers", ".key", ".odt", ".ods", ".odp"
    };

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz"
    };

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
    }

    public ShelfBatchViewModel Batch { get; }
    public ShelfItem Item { get; private set; }
    public BitmapImage? Preview { get; private set; }
    public CardPreviewKind PreviewKind { get; private set; }
    public bool JustCopied { get; private set; }

    public bool IsNonImage => !Item.IsImage;
    public bool IsVideo => IsVideoExtension(Item.Extension);

    public bool ShowFullBleedPreview => Preview != null
        && (PreviewKind == CardPreviewKind.Photo || PreviewKind == CardPreviewKind.Thumbnail);

    public bool ShowIconPreview => Preview != null && PreviewKind == CardPreviewKind.Icon;
    public bool ShowFileBadge => !Item.IsImage && PreviewKind == CardPreviewKind.Badge;
    public bool ShowVideoPlayOverlay => PreviewKind == CardPreviewKind.Thumbnail && Preview != null && IsVideo;
    public bool ShowPlaceholder => Item.IsImage && Item.Status != ShelfItemStatus.Ready;

    // Only show top-left format badge for HEIC photos or full-bleed non-image thumbnails (prevents duplicate PDF badges).
    public bool ShowTopLeftFormatTag => Item.IsHeic || PreviewKind == CardPreviewKind.Thumbnail;
    public string TopLeftTagText => Item.IsHeic ? "HEIC" : ExtensionBadge;
    public Brush TopLeftTagForeground => ResolveFormatTagBrush(Item.IsHeic, Item.Extension);
    public Brush ExtensionBadgeForeground => ResolveFormatTagBrush(isHeic: false, Item.Extension);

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
    public string MenuCopyHeader => Item.IsImage
        ? UiStrings.T("复制图片（直接 Ctrl+V 粘贴）", "Copy image (Ctrl+V)")
        : UiStrings.T("复制文件（直接 Ctrl+V 粘贴）", "Copy file (Ctrl+V)");
    public string MenuPinHeader => UiStrings.T("钉住 / 取消钉住", "Pin / Unpin");
    public string MenuRevealHeader => UiStrings.T("在文件夹中定位", "Show in Explorer");
    public string MenuRemoveHeader => UiStrings.T("仅从面板移出（保留原文件）", "Remove from shelf (keep file)");
    public string MenuRecycleHeader => UiStrings.T("移入 Windows 回收站", "Move to Recycle Bin");
    public string PinTooltip => UiStrings.T("钉住，防止定时移出或清理", "Pin to skip auto-dismiss & recycle");
    public string RemoveTooltip => UiStrings.T("仅移出面板，保留原文件", "Remove from shelf only");
    public string RecycleTooltip => UiStrings.T("移入 Windows 回收站", "Move to Recycle Bin");

    public event PropertyChangedEventHandler? PropertyChanged;

    internal static bool IsVideoExtension(string? extension) =>
        !string.IsNullOrWhiteSpace(extension) && VideoExtensions.Contains(extension);

    internal static string ResolveFormatTagHex(bool isHeic, string? extension)
    {
        if (isHeic) return "#E5E7EB";
        if (string.IsNullOrWhiteSpace(extension)) return "#9CA3AF";
        if (VideoExtensions.Contains(extension)) return "#A78BFA";
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return "#F87171";
        if (DocumentExtensions.Contains(extension)) return "#60A5FA";
        if (ArchiveExtensions.Contains(extension)) return "#FBBF24";
        return "#9CA3AF";
    }

    private static Brush ResolveFormatTagBrush(bool isHeic, string? extension)
    {
        if (isHeic) return NeutralTagBrush;
        if (string.IsNullOrWhiteSpace(extension)) return OtherTagBrush;
        if (VideoExtensions.Contains(extension)) return VideoTagBrush;
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return PdfTagBrush;
        if (DocumentExtensions.Contains(extension)) return DocumentTagBrush;
        if (ArchiveExtensions.Contains(extension)) return ArchiveTagBrush;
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

    public int BeginCopiedFeedback()
    {
        int version = ++_copiedVersion;
        if (!JustCopied)
        {
            JustCopied = true;
            PropertyChanged?.Invoke(this, new(nameof(JustCopied)));
        }
        return version;
    }

    public void EndCopiedFeedback(int version)
    {
        if (version != _copiedVersion || !JustCopied)
            return;
        JustCopied = false;
        PropertyChanged?.Invoke(this, new(nameof(JustCopied)));
    }

    public void SetJustCopied(bool copied)
    {
        _copiedVersion++;
        if (JustCopied == copied) return;
        JustCopied = copied;
        PropertyChanged?.Invoke(this, new(nameof(JustCopied)));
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
    public ObservableCollection<object> Rows { get; } = [];
    public int Count => _tracked.Count;
    public IEnumerable<PhotoViewModel> Tracked => _tracked.Values;
    public bool Contains(PhotoViewModel photo) =>
        _tracked.GetValueOrDefault(photo.Item.OriginalPath) == photo;

    public List<PhotoViewModel> Add(IEnumerable<PersistedShelfEntry> files, int windowSeconds)
    {
        var added = new List<PhotoViewModel>();
        var changed = new HashSet<ShelfBatchViewModel>();
        foreach (var file in files.OrderBy(f => f.ArrivedAt))
        {
            bool pinned = false;
            if (_tracked.TryGetValue(file.OriginalPath, out var previous))
            {
                if (previous.Item.ArrivedAt >= file.ArrivedAt)
                {
                    if (file.IsPinned && !previous.Item.IsPinned) previous.TogglePin();
                    continue;
                }
                pinned = previous.Item.IsPinned;
                Remove([previous]);
            }
            var batch = _batches.FirstOrDefault();
            if (batch == null || Math.Abs((file.ArrivedAt - batch.LastArrival).TotalSeconds) > windowSeconds)
            {
                batch = new(file.ArrivedAt);
                _batches.Insert(0, batch);
                Rows.Insert(0, batch);
            }
            if (file.ArrivedAt > batch.LastArrival) batch.LastArrival = file.ArrivedAt;
            var photo = new PhotoViewModel(batch, file);
            if (pinned && !photo.Item.IsPinned) photo.TogglePin();
            batch.Photos.Add(photo);
            _tracked.Add(file.OriginalPath, photo);
            added.Add(photo);
            changed.Add(batch);
        }
        foreach (var batch in changed)
            if (batch.Photos.Count != 0) UpdateRows(batch);
        return added.Where(Contains).ToList();
    }

    public void Remove(IEnumerable<PhotoViewModel> photos)
    {
        foreach (var group in photos.Where(Contains).GroupBy(p => p.Batch))
        {
            var batch = group.Key;
            foreach (var photo in group)
            {
                _tracked.Remove(photo.Item.OriginalPath);
                batch.Photos.Remove(photo);
            }
            UpdateRows(batch);
            if (batch.Photos.Count == 0)
            {
                _batches.Remove(batch);
                Rows.Remove(batch);
            }
        }
    }

    public void Clear()
    {
        _tracked.Clear();
        _batches.Clear();
        Rows.Clear();
    }

    public void RefreshLocalization()
    {
        foreach (var batch in _batches)
            batch.Refresh();
        foreach (var photo in _tracked.Values)
            photo.Refresh();
    }

    public IReadOnlyList<PersistedShelfEntry> ExportSnapshot(IEnumerable<ShelfItem>? hiddenRecycleItems = null)
    {
        var list = _tracked.Values
            .OrderBy(p => p.Item.ArrivedAt)
            .Select(p => PersistedShelfEntry.FromItem(p.Item, dismissed: false))
            .ToList();

        if (hiddenRecycleItems != null)
        {
            foreach (var item in hiddenRecycleItems)
            {
                if (!_tracked.ContainsKey(item.OriginalPath))
                {
                    list.Add(PersistedShelfEntry.FromItem(item, dismissed: true));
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

    private void UpdateRows(ShelfBatchViewModel batch)
    {
        int index = Rows.IndexOf(batch) + 1;
        for (int i = 0; i < batch.Photos.Count; i += 2, index++)
        {
            var row = new PhotoRow(
                batch.Photos[i],
                batch.Photos.ElementAtOrDefault(i + 1));
            if (index < Rows.Count && Rows[index] is PhotoRow old)
            {
                if (old != row) Rows[index] = row;
            }
            else Rows.Insert(index, row);
        }
        while (index < Rows.Count && Rows[index] is PhotoRow) Rows.RemoveAt(index);
        batch.Refresh();
    }
}
