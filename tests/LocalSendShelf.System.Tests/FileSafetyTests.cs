using System.IO;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Models;
using Xunit;

namespace LocalSendShelf.System.Tests;

public sealed class FileSafetyTests
{
    private readonly IFileSafetyService _service = new FileSafetyService();
    private static AppSettings Authorized(TempDirectory dir) => new()
    {
        AutoRecycleAuthorizedDirectory = dir.Root,
        EnableAutoRecycleOriginals = true,
        AutoRecycleConfirmedByUser = true,
        AutoRecycleAfterHours = 24
    };

    [Theory]
    [InlineData(false, false, 24)]
    [InlineData(false, true, 24)]
    [InlineData(true, false, 24)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, -1)]
    public async Task Sweep_RequiresAllThreeGuards(bool enabled, bool confirmed, int hours)
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile("guard.jpg");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-48));
        var settings = Authorized(dir) with
        {
            EnableAutoRecycleOriginals = enabled,
            AutoRecycleConfirmedByUser = confirmed,
            AutoRecycleAfterHours = hours
        };

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([Item(file)], settings));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void CaptureFileIdentity_IsStableAndRejectsMissingFilesAndDirectories()
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile("identity.jpg");
        string? identity = _service.CaptureFileIdentity(file);
        Assert.NotNull(identity);
        Assert.Matches("^[0-9A-F]{8}:[0-9A-F]{8}:[0-9A-F]{8}$", identity);
        Assert.Equal(identity, _service.CaptureFileIdentity(file));
        Assert.Null(_service.CaptureFileIdentity(dir.FilePath("missing.jpg")));
        Assert.Null(_service.CaptureFileIdentity(dir.Root));
        using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Null(_service.CaptureFileIdentity(file));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Sweep_WatchDirectoryAloneNeverAuthorizesRecycle(string? authorization)
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile("watch-only.jpg");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-48));
        var settings = Authorized(dir) with { WatchDirectory = dir.Root, AutoRecycleAuthorizedDirectory = authorization };

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([Item(file)], settings));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Sweep_RejectsNewFileWithSamePathSizeAndTimestamp()
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile("same.jpg");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-48));
        var original = RecordedItem(file);

        File.Delete(file);
        File.WriteAllBytes(file, [4, 5, 6]);
        File.SetLastWriteTimeUtc(file, new DateTime(original.FileLastWriteUtcTicks, DateTimeKind.Utc));
        var replacement = RecordedItem(file);
        Assert.Equal(original.FileSizeBytes, replacement.FileSizeBytes);
        Assert.Equal(original.FileLastWriteUtcTicks, replacement.FileLastWriteUtcTicks);
        Assert.NotEqual(original.FileIdentityKey, replacement.FileIdentityKey);

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([original], Authorized(dir)));
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Sweep_RequiresExactRecordedTicksAndSizeEvenForZero()
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile("changed.jpg");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-48));
        var original = RecordedItem(file);
        var wrongTime = original with { FileLastWriteUtcTicks = original.FileLastWriteUtcTicks + 1 };
        var wrongSize = original with { FileSizeBytes = 0 };

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([wrongTime], Authorized(dir)));
        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([wrongSize], Authorized(dir)));
        Assert.True(File.Exists(file));
        Assert.Equal(1, await _service.RunAutoRecycleSweepAsync([original], Authorized(dir)));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Sweep_OnlyRecyclesTrackedExpiredUnpinnedFile()
    {
        using var dir = new TempDirectory();
        var expired = dir.CreateFile($"LocalSendShelf-test-回收-{Guid.NewGuid():N}.jpg");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddHours(-48));
        var pinned = dir.CreateFile("pinned.jpg");
        File.SetLastWriteTimeUtc(pinned, DateTime.UtcNow.AddHours(-48));
        var recent = dir.CreateFile("recent.jpg");
        var untracked = dir.CreateFile("untracked.jpg");
        var settings = Authorized(dir);
        ShelfItem[] tracked =
        [
            Item(expired), Item(pinned) with { IsPinned = true },
            Item(recent) with { ArrivedAt = DateTimeOffset.UtcNow.AddMinutes(-10) },
            Item(dir.FilePath("missing.jpg"))
        ];
        Assert.Equal(1, await _service.RunAutoRecycleSweepAsync(tracked, settings));
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(pinned));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(untracked));
        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync(tracked, settings));
    }

    [Fact]
    public async Task Sweep_SkipsReplacedOrModifiedOrOutOfScopeFiles()
    {
        using var dir = new TempDirectory();
        using var otherDir = new TempDirectory();

        var sizeChanged = dir.FilePath("replaced.jpg");
        File.WriteAllBytes(sizeChanged, [1, 2, 3, 4, 5, 6]);
        File.SetLastWriteTimeUtc(sizeChanged, DateTime.UtcNow.AddHours(-48));

        var newlyModified = dir.CreateFile("modified.jpg"); // LastWriteTimeUtc = now (> ArrivedAt + 2min)

        var outsideFile = otherDir.CreateFile("outside.jpg");
        File.SetLastWriteTimeUtc(outsideFile, DateTime.UtcNow.AddHours(-48));

        var settings = Authorized(dir) with { WatchDirectory = otherDir.Root };
        ShelfItem[] tracked = [Item(sizeChanged), Item(newlyModified), Item(outsideFile)];

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync(tracked, settings));
        Assert.True(File.Exists(sizeChanged));
        Assert.True(File.Exists(newlyModified));
        Assert.True(File.Exists(outsideFile));

        // Refuse to recycle when no directory is explicitly authorized (e.g. auto-detect fallback).
        var unbound = Authorized(dir) with { WatchDirectory = null, AutoRecycleAuthorizedDirectory = null };
        var expiredUnbound = dir.CreateFile("unbound.jpg");
        File.SetLastWriteTimeUtc(expiredUnbound, DateTime.UtcNow.AddHours(-48));
        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([Item(expiredUnbound)], unbound));
        Assert.True(File.Exists(expiredUnbound));
    }

    [Fact]
    public async Task Sweep_ProtectsPinnedOrRecentDuplicatePaths()
    {
        using var dir = new TempDirectory();
        var pinned = dir.CreateFile("pinned.jpg");
        var recent = dir.CreateFile("recent.jpg");
        File.SetLastWriteTimeUtc(pinned, DateTime.UtcNow.AddHours(-48));
        File.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddHours(-48));
        ShelfItem[] tracked =
        [
            Item(dir.FilePath(@".\PINNED.jpg")) with { IsPinned = true }, Item(pinned),
            Item(recent), Item(dir.FilePath(@"sub\..\recent.jpg")) with { ArrivedAt = DateTimeOffset.UtcNow }
        ];
        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync(tracked, Authorized(dir)));
        Assert.True(File.Exists(pinned));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public async Task Recycle_RefusesDirectoryWildcardsMultiplePathsAndCancellation()
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile("keep.png");
        Assert.False(await _service.MoveToRecycleBinAsync(dir.Root));
        Assert.False(await _service.MoveToRecycleBinAsync(dir.FilePath("*.png")));
        Assert.False(await _service.MoveToRecycleBinAsync(file + "\0" + file));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.MoveToRecycleBinAsync(file, new CancellationToken(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.RunAutoRecycleSweepAsync([Item(file)], Authorized(dir), new CancellationToken(true)));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void PreDelete_AbortsForMissingRecycleFlagCancellationOrChangedTarget()
    {
        const int abort = unchecked((int)0x80004004);
        using var dir = new TempDirectory();
        using var cancellation = new CancellationTokenSource();
        var path = dir.CreateFile("queued.jpg");
        var item = new ShellItem(path);
        var request = new FileSafetyService.AutoRecycleRequest(dir.Root, RecordedItem(path));
        var sink = FileSafetyService.RecycleProgressSink.Prepare(path, request, cancellation.Token);
        Assert.NotNull(sink);
        Assert.Equal(abort, sink.PreDeleteItem(0, item));
        Assert.Equal(abort, sink.PreDeleteItem(0x80, new ShellItem(dir.CreateFile("other.jpg"))));
        Assert.Equal(0, sink.PreDeleteItem(0x80, item));

        File.Delete(path);
        File.WriteAllBytes(path, [4, 5, 6]);
        File.SetLastWriteTimeUtc(path, new DateTime(request.Item.FileLastWriteUtcTicks, DateTimeKind.Utc));
        Assert.NotEqual(request.Item.FileIdentityKey, _service.CaptureFileIdentity(path));
        Assert.Equal(abort, sink.PreDeleteItem(0x80, item));

        var manual = FileSafetyService.RecycleProgressSink.Prepare(path, null, cancellation.Token);
        Assert.NotNull(manual);
        cancellation.Cancel();
        Assert.Equal(abort, manual.PreDeleteItem(0x80, item));
    }

    [Fact]
    public void PostDelete_RequiresSuccessfulResultAndNewRecycleBinItem()
    {
        using var dir = new TempDirectory();
        var path = dir.CreateFile("queued.jpg");
        var item = new ShellItem(path);
        var sink = FileSafetyService.RecycleProgressSink.Prepare(path, null, default);
        Assert.NotNull(sink);
        Assert.Equal(0, sink.PreDeleteItem(0x80, item));
        File.Delete(path);
        sink.PostDeleteItem(0x80, item, 0, null);
        Assert.False(sink.Recycled);
        sink.PostDeleteItem(0x80, item, -1, item);
        Assert.False(sink.Recycled);
    }

    [Fact]
    public async Task Recycle_ReturnsTrueForConfirmedWindowsRecycleBinItem()
    {
        using var dir = new TempDirectory();
        var file = dir.CreateFile($"LocalSendShelf-test-{Guid.NewGuid():N}.jpg");
        Assert.True(await _service.MoveToRecycleBinAsync(file));
        Assert.False(File.Exists(file));
    }

    private sealed class ShellItem(string path) : FileSafetyService.IShellItem
    {
        public int GetDisplayName(uint format, out string result)
        {
            result = path;
            return 0;
        }

        public int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv) => throw new NotSupportedException();
        public int GetParent(out FileSafetyService.IShellItem parent) => throw new NotSupportedException();
        public int GetAttributes(uint mask, out uint attributes) => throw new NotSupportedException();
        public int Compare(FileSafetyService.IShellItem other, uint hint, out int order) => throw new NotSupportedException();
    }

    private ShelfItem RecordedItem(string path)
    {
        var id = _service.CaptureFileIdentity(path);
        Assert.NotNull(id);
        var file = new FileInfo(path);
        return Item(path) with
        {
            FileIdentityKey = id,
            FileLastWriteUtcTicks = file.LastWriteTimeUtc.Ticks,
            FileSizeBytes = file.Length
        };
    }

    private static ShelfItem Item(string path) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        BatchId = "test",
        OriginalPath = path,
        FileName = Path.GetFileName(path),
        Extension = Path.GetExtension(path),
        FileSizeBytes = 3,
        ArrivedAt = DateTimeOffset.UtcNow.AddHours(-48)
    };
}
