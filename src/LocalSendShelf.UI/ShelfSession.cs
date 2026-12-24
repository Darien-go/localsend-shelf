using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.UI;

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

internal sealed class PhotoViewModel(ShelfBatchViewModel batch, PersistedShelfEntry file) : INotifyPropertyChanged
{
    public ShelfBatchViewModel Batch { get; } = batch;
    public ShelfItem Item { get; private set; } = file.ToItem(batch.Id);
    public BitmapImage? Preview { get; private set; }

    public bool IsNonImage => !Item.IsImage;
    public bool ShowImagePreview => Item.IsImage && Preview != null;
    public bool ShowShellPreview => !Item.IsImage && Preview != null;
    public bool ShowFileBadge => !Item.IsImage && Preview == null;
    public bool ShowPlaceholder => Item.IsImage && Item.Status != ShelfItemStatus.Ready;
    public bool ShowTopLeftFormatTag => Item.IsHeic || !Item.IsImage;
    public string TopLeftTagText => Item.IsHeic ? "HEIC" : ExtensionBadge;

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

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} MB"
    };

    private static string FormatTime(DateTime local)
    {
        var today = DateTime.Today;
        if (local.Date == today) return local.ToString("HH:mm");
        if (local.Date == today.AddDays(-1)) return UiStrings.T("昨天 ", "Yesterday ") + local.ToString("HH:mm");
        return local.ToString("MM-dd HH:mm");
    }

    public void Refresh() => PropertyChanged?.Invoke(this, new(null));

    public void TogglePin()
    {
        Item = Item with { IsPinned = !Item.IsPinned };
        PropertyChanged?.Invoke(this, new(nameof(Item)));
    }

    public void SetPreview(ThumbnailResult? result, BitmapImage? preview)
    {
        Preview = preview;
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

    public void SetFilePreview(string? thumbnailPath, BitmapImage? preview)
    {
        Preview = preview;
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
