using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.UI;

internal sealed record PersistedShelfEntry(
    string OriginalPath,
    long FileSizeBytes,
    DateTimeOffset ArrivedAt,
    bool IsPinned,
    bool DismissedFromShelf = false);

// 2-column virtualized row for a compact, balanced bottom-right shelf.
internal sealed record PhotoRow(PhotoViewModel Col0, PhotoViewModel? Col1);

internal sealed class ShelfBatchViewModel(DateTimeOffset started) : INotifyPropertyChanged
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset _started = started;
    public DateTimeOffset LastArrival { get; set; } = started;
    public List<PhotoViewModel> Photos { get; } = [];
    public string Caption => $"{_started.LocalDateTime:HH:mm} · {Photos.Count} 张";
    public bool CanDragAll => Photos.Count >= 2;
    public string DragLabel => $"拖出本轮全部 ({Photos.Count})";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new(null));
}

internal sealed class PhotoViewModel(ShelfBatchViewModel batch, FileArrivedEventArgs file) : INotifyPropertyChanged
{
    public ShelfBatchViewModel Batch { get; } = batch;
    public ShelfItem Item { get; private set; } = new()
    {
        Id = Guid.NewGuid().ToString("N"),
        BatchId = batch.Id,
        OriginalPath = file.FilePath,
        Extension = Path.GetExtension(file.FilePath).ToLowerInvariant(),
        FileName = Path.GetFileName(file.FilePath),
        ArrivedAt = file.ArrivedAt,
        FileSizeBytes = file.FileSizeBytes
    };
    public BitmapImage? Preview { get; private set; }
    public string Hint => Item.ErrorMessage ?? Item.OriginalPath;
    public string MetaText => $"{FormatSize(Item.FileSizeBytes)} · {FormatTime(Item.ArrivedAt.LocalDateTime)}";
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
        if (local.Date == today.AddDays(-1)) return "昨天 " + local.ToString("HH:mm");
        return local.ToString("MM-dd HH:mm");
    }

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
            ErrorMessage = preview == null ? "预览失败，右键可在文件夹中查看原图" : null,
            ThumbnailPath = result?.ThumbnailPath,
            PixelWidth = result?.OriginalWidth ?? 0,
            PixelHeight = result?.OriginalHeight ?? 0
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

internal sealed class ShelfSession
{
    private readonly Dictionary<string, PhotoViewModel> _tracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ShelfBatchViewModel> _batches = [];
    public ObservableCollection<object> Rows { get; } = [];
    public int Count => _tracked.Count;
    public IEnumerable<PhotoViewModel> Tracked => _tracked.Values;
    public bool Contains(PhotoViewModel photo) =>
        _tracked.GetValueOrDefault(photo.Item.OriginalPath) == photo;

    public List<PhotoViewModel> Add(List<FileArrivedEventArgs> files, int windowSeconds)
    {
        var added = new List<PhotoViewModel>();
        var changed = new HashSet<ShelfBatchViewModel>();
        foreach (var file in files.OrderBy(f => f.ArrivedAt))
        {
            bool pinned = false;
            if (_tracked.TryGetValue(file.FilePath, out var previous))
            {
                if (previous.Item.ArrivedAt >= file.ArrivedAt) continue;
                pinned = previous.Item.IsPinned;
                Remove([previous]);
            }
            var batch = _batches.FirstOrDefault();
            if (batch == null || (file.ArrivedAt - batch.LastArrival).TotalSeconds > windowSeconds)
            {
                batch = new(file.ArrivedAt);
                _batches.Insert(0, batch);
                Rows.Insert(0, batch);
            }
            if (file.ArrivedAt > batch.LastArrival) batch.LastArrival = file.ArrivedAt;
            var photo = new PhotoViewModel(batch, file);
            if (pinned) photo.TogglePin();
            batch.Photos.Add(photo);
            _tracked.Add(file.FilePath, photo);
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

    public IReadOnlyList<PersistedShelfEntry> ExportSnapshot(IEnumerable<ShelfItem>? hiddenRecycleItems = null)
    {
        var list = _tracked.Values
            .OrderBy(p => p.Item.ArrivedAt)
            .Select(p => new PersistedShelfEntry(
                p.Item.OriginalPath,
                p.Item.FileSizeBytes,
                p.Item.ArrivedAt,
                p.Item.IsPinned,
                DismissedFromShelf: false))
            .ToList();

        if (hiddenRecycleItems != null)
        {
            foreach (var item in hiddenRecycleItems)
            {
                if (!_tracked.ContainsKey(item.OriginalPath))
                {
                    list.Add(new PersistedShelfEntry(
                        item.OriginalPath,
                        item.FileSizeBytes,
                        item.ArrivedAt,
                        item.IsPinned,
                        DismissedFromShelf: true));
                }
            }
        }
        return list;
    }

    public List<PhotoViewModel> Restore(IEnumerable<PersistedShelfEntry> entries, int windowSeconds)
    {
        var list = entries.OrderBy(e => e.ArrivedAt).ToList();
        var pinnedPaths = new HashSet<string>(
            list.Where(e => e.IsPinned).Select(e => e.OriginalPath),
            StringComparer.OrdinalIgnoreCase);
        var files = list.Select(e => new FileArrivedEventArgs(e.OriginalPath, e.FileSizeBytes, e.ArrivedAt)).ToList();
        var added = Add(files, windowSeconds);
        foreach (var photo in added)
            if (pinnedPaths.Contains(photo.Item.OriginalPath) && !photo.Item.IsPinned)
                photo.TogglePin();
        return added;
    }

    public List<PhotoViewModel> FindExpiredForDismiss(TimeSpan maxAge, DateTimeOffset now) =>
        _tracked.Values
            .Where(p => !p.Item.IsPinned && (now - p.Item.ArrivedAt) >= maxAge)
            .ToList();

    public static IReadOnlyList<PersistedShelfEntry> LoadSnapshotFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return [];
            using var stream = File.OpenRead(filePath);
            return JsonSerializer.Deserialize<List<PersistedShelfEntry>>(stream) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void SaveSnapshotFile(string filePath, IReadOnlyList<PersistedShelfEntry> entries)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries));
            File.Move(tmp, filePath, overwrite: true);
        }
        catch
        {
            // Session persistence is best-effort and must never interrupt the shelf UI.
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
