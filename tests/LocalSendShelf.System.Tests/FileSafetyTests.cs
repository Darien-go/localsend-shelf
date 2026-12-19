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

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([RecordedItem(file)], settings));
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

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([RecordedItem(file)], settings));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Sweep_RefusesMissingFileIdentity(string? identity)
    {
        using var dir = new TempDirectory();
        var path = dir.CreateFile("no-identity.jpg");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-48));
        var item = RecordedItem(path) with { FileIdentityKey = identity };

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([item], Authorized(dir)));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.Null(FileSafetyService.RecycleProgressSink.Prepare(path, new(dir.Root, item), default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Sweep_RefusesMissingOrInvalidWriteTicks(long ticks)
    {
        using var dir = new TempDirectory();
        var path = dir.CreateFile("no-timestamp.jpg");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-48));
        var item = RecordedItem(path) with { FileLastWriteUtcTicks = ticks };

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([item], Authorized(dir)));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.Null(FileSafetyService.RecycleProgressSink.Prepare(path, new(dir.Root, item), default));
    }

    [Fact]
    public async Task Sweep_RefusesZeroSizeEvenWhenItMatchesTheFile()
    {
        using var dir = new TempDirectory();
        var path = dir.FilePath("empty.jpg");
        File.WriteAllBytes(path, []);
        var item = RecordedItem(path);

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([item], Authorized(dir)));
        Assert.True(File.Exists(path));
        Assert.Null(FileSafetyService.RecycleProgressSink.Prepare(path, new(dir.Root, item), default));
    }

    [Fact]
    public async Task Sweep_RefusesIncompleteOrConflictingDuplicateRecords()
    {
        using var dir = new TempDirectory();
        var path = dir.CreateFile("duplicate.jpg");
        var original = RecordedItem(path);
        var older = original with { ArrivedAt = original.ArrivedAt.AddHours(-1) };
        var incomplete = older with { FileIdentityKey = null };
        var conflicting = older with { FileLastWriteUtcTicks = original.FileLastWriteUtcTicks + 1 };

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([original, incomplete], Authorized(dir)));
        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([conflicting, original], Authorized(dir)));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        Assert.Equal(1, await _service.RunAutoRecycleSweepAsync([older, original], Authorized(dir)));
        Assert.False(File.Exists(path));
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
        var missing = RecordedItem(dir.CreateFile("missing.jpg"));
        File.Delete(missing.OriginalPath);
        var settings = Authorized(dir);
        ShelfItem[] tracked =
        [
            RecordedItem(expired), RecordedItem(pinned) with { IsPinned = true },
            RecordedItem(recent) with { ArrivedAt = DateTimeOffset.UtcNow.AddMinutes(-10) },
            missing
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

        var sizeChanged = dir.CreateFile("replaced.jpg");
        var beforeResize = RecordedItem(sizeChanged);
        File.WriteAllBytes(sizeChanged, [1, 2, 3, 4, 5, 6]);
        File.SetLastWriteTimeUtc(sizeChanged, new DateTime(beforeResize.FileLastWriteUtcTicks, DateTimeKind.Utc));

        var newlyModified = dir.CreateFile("modified.jpg");
        File.SetLastWriteTimeUtc(newlyModified, DateTime.UtcNow.AddHours(-48));
        var beforeEdit = RecordedItem(newlyModified);
        File.SetLastWriteTimeUtc(newlyModified, DateTime.UtcNow);

        var outsideFile = otherDir.CreateFile("outside.jpg");
        File.SetLastWriteTimeUtc(outsideFile, DateTime.UtcNow.AddHours(-48));

        var settings = Authorized(dir) with { WatchDirectory = otherDir.Root };
        ShelfItem[] tracked = [beforeResize, beforeEdit, RecordedItem(outsideFile)];

        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync(tracked, settings));
        Assert.True(File.Exists(sizeChanged));
        Assert.True(File.Exists(newlyModified));
        Assert.True(File.Exists(outsideFile));

        // Refuse to recycle when no directory is explicitly authorized (e.g. auto-detect fallback).
        var unbound = Authorized(dir) with { WatchDirectory = null, AutoRecycleAuthorizedDirectory = null };
        var expiredUnbound = dir.CreateFile("unbound.jpg");
        File.SetLastWriteTimeUtc(expiredUnbound, DateTime.UtcNow.AddHours(-48));
        Assert.Equal(0, await _service.RunAutoRecycleSweepAsync([RecordedItem(expiredUnbound)], unbound));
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
            RecordedItem(dir.FilePath(@".\PINNED.jpg")) with { IsPinned = true }, RecordedItem(pinned),
            RecordedItem(recent), RecordedItem(dir.FilePath(@"sub\..\recent.jpg")) with { ArrivedAt = DateTimeOffset.UtcNow }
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
            _service.RunAutoRecycleSweepAsync([RecordedItem(file)], Authorized(dir), new CancellationToken(true)));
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
        return new ShelfItem
        {
            Id = Guid.NewGuid().ToString("N"),
            BatchId = "test",
            OriginalPath = path,
            FileName = file.Name,
            Extension = file.Extension,
            ArrivedAt = DateTimeOffset.UtcNow.AddHours(-48),
            FileIdentityKey = id,
            FileLastWriteUtcTicks = file.LastWriteTimeUtc.Ticks,
            FileSizeBytes = file.Length
        };
    }
}
