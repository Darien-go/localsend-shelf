using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

    [Fact]
    public void RevealInExplorer_ThrowsFileNotFoundForMissingEmptyDirectoryOrQuotedPaths()
    {
        using var dir = new TempDirectory();
        Assert.Throws<FileNotFoundException>(() => _service.RevealInExplorer(""));
        Assert.Throws<FileNotFoundException>(() => _service.RevealInExplorer("   "));
        Assert.Throws<FileNotFoundException>(() => _service.RevealInExplorer(dir.FilePath("does-not-exist.jpg")));
        Assert.Throws<FileNotFoundException>(() => _service.RevealInExplorer(dir.Root));
        Assert.Throws<FileNotFoundException>(() => _service.RevealInExplorer(dir.FilePath("bad\"quote.jpg")));
    }

    [Fact]
    public void BuildExplorerSelectArguments_HandlesSpacesCommasUnicodeAndRejectsQuotes()
    {
        using var dir = new TempDirectory();
        string nestedDir = Path.Combine(dir.Root, "My Photos, 2026");
        Directory.CreateDirectory(nestedDir);
        string file = Path.Combine(nestedDir, "img (1), 风景.jpg");
        File.WriteAllBytes(file, [1, 2, 3]);

        string relativeLike = Path.Combine(nestedDir, ".", "sub", "..", "img (1), 风景.jpg");
        string expectedFullPath = Path.GetFullPath(file);
        string args = FileSafetyService.BuildExplorerSelectArguments(relativeLike);

        Assert.Equal($"/select,\"{expectedFullPath}\"", args);
        Assert.DoesNotContain("/select, ", args);

        var startInfo = FileSafetyService.CreateExplorerSelectStartInfo(relativeLike);
        Assert.False(startInfo.UseShellExecute);
        Assert.EndsWith("explorer.exe", startInfo.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(args, startInfo.Arguments);

        Assert.Throws<ArgumentException>(() => FileSafetyService.BuildExplorerSelectArguments(""));
        Assert.Throws<ArgumentException>(() => FileSafetyService.BuildExplorerSelectArguments("   "));
        Assert.Throws<ArgumentException>(() => FileSafetyService.BuildExplorerSelectArguments(@"C:\test\a""b.jpg"));
        Assert.Throws<ArgumentException>(() => FileSafetyService.BuildExplorerSelectArguments("C:\\test\\a\0b.jpg"));
        Assert.Throws<ArgumentException>(() => FileSafetyService.BuildExplorerSelectArguments("C:\\test\\a\r\nb.jpg"));
    }

    [Fact]
    public void RevealInExplorerCore_UsesShellApiFirstAndFallsBackOnNonZeroOrComException()
    {
        using var dir = new TempDirectory();
        string subDir = Path.Combine(dir.Root, "Folder With Space, Comma");
        Directory.CreateDirectory(subDir);
        string file = Path.Combine(subDir, "photo, 01 中文.jpg");
        File.WriteAllBytes(file, [1, 2, 3]);
        string nonNormalized = Path.Combine(subDir, ".", "photo, 01 中文.jpg");
        string expectedFullPath = Path.GetFullPath(file);

        // Shell API succeeds (returns 0): fallback must not be invoked.
        string? shellPath = null;
        string? fallbackPath = null;
        FileSafetyService.RevealInExplorerCore(
            nonNormalized,
            p => { shellPath = p; return 0; },
            p => fallbackPath = p);
        Assert.Equal(expectedFullPath, shellPath);
        Assert.Null(fallbackPath);

        // Shell API returns non-zero HRESULT: safely fall back to explorer.exe.
        shellPath = null;
        fallbackPath = null;
        FileSafetyService.RevealInExplorerCore(
            nonNormalized,
            p => { shellPath = p; return unchecked((int)0x80004005); },
            p => fallbackPath = p);
        Assert.Equal(expectedFullPath, shellPath);
        Assert.Equal(expectedFullPath, fallbackPath);

        // Shell API throws COMException: safely fall back to explorer.exe.
        fallbackPath = null;
        FileSafetyService.RevealInExplorerCore(
            nonNormalized,
            _ => throw new COMException("Simulated Shell failure"),
            p => fallbackPath = p);
        Assert.Equal(expectedFullPath, fallbackPath);
    }

    [Fact]
    public async Task TryResolvePidl_ResolvesPathsWithSpacesCommasAndUnicodeInMtaAndSta()
    {
        using var dir = new TempDirectory();
        string subDir = Path.Combine(dir.Root, "Album 2026, 杭州 & Space");
        Directory.CreateDirectory(subDir);
        string file = Path.Combine(subDir, "IMG_001, 原图 (1).jpg");
        File.WriteAllBytes(file, [1, 2, 3]);
        string fullPath = Path.GetFullPath(file);

        // Verify from default/MTA thread.
        Assert.True(FileSafetyService.TryResolvePidl(fullPath));
        Assert.False(FileSafetyService.TryResolvePidl(Path.Combine(subDir, "missing, file.jpg")));

        // Verify from explicit STA thread without popping up Explorer.
        var staResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { staResult.SetResult(FileSafetyService.TryResolvePidl(fullPath)); }
            catch (Exception ex) { staResult.SetException(ex); }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(await staResult.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void RecycleOperationFlags_ExcludesWantNukeWarningAndEnforcesSilentRecycle()
    {
        const uint fofWantNukeWarning = 0x00004000;
        const uint fofSilent = 0x00000004;
        const uint fofNoConfirmation = 0x00000010;
        const uint fofAllowUndo = 0x00000040;
        const uint fofNoErrorUi = 0x00000400;
        const uint fofxRecycleOnDelete = 0x00080000;
        const uint fofxEarlyFailure = 0x00100000;

        uint flags = FileSafetyService.RecycleOperationFlags;
        Assert.Equal(0u, flags & fofWantNukeWarning);
        Assert.Equal(fofAllowUndo, flags & fofAllowUndo);
        Assert.Equal(fofSilent, flags & fofSilent);
        Assert.Equal(fofNoConfirmation, flags & fofNoConfirmation);
        Assert.Equal(fofNoErrorUi, flags & fofNoErrorUi);
        Assert.Equal(fofxRecycleOnDelete, flags & fofxRecycleOnDelete);
        Assert.Equal(fofxEarlyFailure, flags & fofxEarlyFailure);
    }

    [Fact]
    public void NukeOnDelete_ParsesVolumeGuidAndTripsCircuitBreakerWhenEnabled()
    {
        const string sampleGuid = "{12345678-1234-1234-1234-1234567890ab}";
        Assert.Equal(sampleGuid, FileSafetyService.TryExtractVolumeGuid($@"\\?\Volume{sampleGuid}\"));
        Assert.Null(FileSafetyService.TryExtractVolumeGuid(null));
        Assert.Null(FileSafetyService.TryExtractVolumeGuid(@"\\?\Volume{not-a-guid}\"));
        Assert.Null(FileSafetyService.TryExtractVolumeGuid(@"C:\"));

        using var dir = new TempDirectory();
        string root = Path.GetPathRoot(dir.Root)!;
        string? liveGuid = FileSafetyService.TryGetVolumeGuid(root);
        Assert.NotNull(liveGuid);
        Assert.True(Guid.TryParse(liveGuid, out _));

        Assert.True(FileSafetyService.IsVolumeNukeOnDeleteEnabled(root, _ => sampleGuid, _ => 1));
        Assert.True(FileSafetyService.IsVolumeNukeOnDeleteEnabled(root, _ => sampleGuid, _ => 1u));
        Assert.True(FileSafetyService.IsVolumeNukeOnDeleteEnabled(root, _ => sampleGuid, _ => 1L));
        Assert.False(FileSafetyService.IsVolumeNukeOnDeleteEnabled(root, _ => sampleGuid, _ => 0));
        Assert.False(FileSafetyService.IsVolumeNukeOnDeleteEnabled(root, _ => sampleGuid, _ => null));
        Assert.False(FileSafetyService.IsVolumeNukeOnDeleteEnabled(root, _ => null, _ => 1));
        Assert.False(FileSafetyService.IsVolumeNukeOnDeleteEnabled(
            root, _ => sampleGuid, _ => throw new UnauthorizedAccessException("simulated")));
    }

    [Fact]
    public void NormalizePath_AcceptsDriveAndUncWithCommasWhileRejectingUnsafePaths()
    {
        Assert.Equal(@"C:\Users\Demo\photo, 1.jpg", FileSafetyService.NormalizePath(@"C:\Users\Demo\photo, 1.jpg"));
        Assert.Equal(
            @"\\nas-server\Photos Share\2026, Hangzhou\IMG_001, 原图.jpg",
            FileSafetyService.NormalizePath(@"\\nas-server\Photos Share\2026, Hangzhou\IMG_001, 原图.jpg"));

        Assert.Null(FileSafetyService.NormalizePath(null));
        Assert.Null(FileSafetyService.NormalizePath("   "));
        Assert.Null(FileSafetyService.NormalizePath(@"relative\photo.jpg"));
        Assert.Null(FileSafetyService.NormalizePath(@"C:\Users\Demo\*.jpg"));
        Assert.Null(FileSafetyService.NormalizePath(@"C:\Users\Demo\photo.jpg:ads"));
        Assert.Null(FileSafetyService.NormalizePath(@"\\?\C:\Users\Demo\photo.jpg"));
        Assert.Null(FileSafetyService.NormalizePath(@"\\.\PhysicalDrive0"));
        Assert.Null(FileSafetyService.NormalizePath(@"\\server\share\file:stream.jpg"));
    }

    [Fact]
    public void RevealResolvedPathCore_PassesUncWithCommaToShellApiFirst()
    {
        const string uncWithComma = @"\\fileserver\Team Photos\Album, 2026\IMG_001, 风景.jpg";

        string? shellTarget = null;
        string? fallbackTarget = null;
        FileSafetyService.RevealResolvedPathCore(
            uncWithComma,
            p => { shellTarget = p; return 0; },
            p => fallbackTarget = p);

        Assert.Equal(uncWithComma, shellTarget);
        Assert.Null(fallbackTarget);

        shellTarget = null;
        fallbackTarget = null;
        FileSafetyService.RevealResolvedPathCore(
            uncWithComma,
            p => { shellTarget = p; return unchecked((int)0x80004005); },
            p => fallbackTarget = p);

        Assert.Equal(uncWithComma, shellTarget);
        Assert.Equal(uncWithComma, fallbackTarget);
    }

    [Fact]
    public async Task DispatchRevealInExplorerAsync_RunsOnBackgroundStaWithoutBlockingCallerSta()
    {
        using var dir = new TempDirectory();
        string file = dir.CreateFile("reveal, async.jpg");

        var callerDone = new TaskCompletionSource<(int CallerId, int WorkerId, ApartmentState WorkerState, long DispatchMs, Task WorkerTask)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var callerThread = new Thread(() =>
        {
            try
            {
                int callerId = Environment.CurrentManagedThreadId;
                int workerId = 0;
                var workerState = ApartmentState.Unknown;

                var sw = global::System.Diagnostics.Stopwatch.StartNew();
                Task workerTask = FileSafetyService.DispatchRevealInExplorerAsync(
                    file,
                    _ =>
                    {
                        workerId = Environment.CurrentManagedThreadId;
                        workerState = Thread.CurrentThread.GetApartmentState();
                        Thread.Sleep(150);
                        return 0;
                    },
                    _ => { });
                sw.Stop();

                workerTask.GetAwaiter().GetResult();
                callerDone.SetResult((callerId, workerId, workerState, sw.ElapsedMilliseconds, workerTask));
            }
            catch (Exception ex)
            {
                callerDone.SetException(ex);
            }
        })
        {
            IsBackground = true
        };
        callerThread.SetApartmentState(ApartmentState.STA);
        callerThread.Start();

        var result = await callerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(result.CallerId, result.WorkerId);
        Assert.Equal(ApartmentState.STA, result.WorkerState);
        Assert.True(result.DispatchMs < 120, $"Dispatch should not block caller STA thread (took {result.DispatchMs}ms).");

        // Unhandled exception in fallback must be safely swallowed without faulting the task.
        await FileSafetyService.DispatchRevealInExplorerAsync(
            file,
            _ => unchecked((int)0x80004005),
            _ => throw new InvalidOperationException("Simulated explorer launch failure"))
            .WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TryExtractShellPreviewAsync_ExtractsCachesAndHandlesInvalidInputsSafely()
    {
        using var dir = new TempDirectory();
        string cacheRoot = dir.FilePath("cache");

        // Invalid, missing, or canceled inputs must return null and never throw.
        Assert.Null(await _service.TryExtractShellPreviewAsync("", cacheRoot));
        Assert.Null(await _service.TryExtractShellPreviewAsync(dir.FilePath("missing.pdf"), cacheRoot));
        Assert.Null(await _service.TryExtractShellPreviewAsync(dir.CreateFile("canceled.txt"), cacheRoot, 128, new CancellationToken(true)));
        Assert.Null(await _service.TryExtractShellPreviewAsync(dir.CreateFile("nocache.txt"), ""));

        string docFile = dir.FilePath("sample, report.txt");
        File.WriteAllText(docFile, "LocalSend Shelf shell icon preview test");

        string? firstPreview = await _service.TryExtractShellPreviewAsync(docFile, cacheRoot, maxPixelSize: 128);
        Assert.NotNull(firstPreview);
        Assert.True(File.Exists(firstPreview));
        Assert.Contains(Path.Combine(cacheRoot, "shell-icons"), firstPreview, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".png", firstPreview, StringComparison.OrdinalIgnoreCase);

        byte[] pngBytes = File.ReadAllBytes(firstPreview);
        Assert.True(pngBytes.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes[..8]);

        // Second call hits the disk cache directly without regenerating the file.
        DateTime firstWriteTime = File.GetLastWriteTimeUtc(firstPreview);
        string? cachedPreview = await _service.TryExtractShellPreviewAsync(docFile, cacheRoot, maxPixelSize: 128);
        Assert.Equal(firstPreview, cachedPreview);
        Assert.Equal(firstWriteTime, File.GetLastWriteTimeUtc(firstPreview));

        // Modifying the file changes size/timestamp and produces a distinct cache key.
        File.WriteAllText(docFile, "LocalSend Shelf shell icon preview test - updated content");
        File.SetLastWriteTimeUtc(docFile, DateTime.UtcNow.AddSeconds(5));
        string? updatedPreview = await _service.TryExtractShellPreviewAsync(docFile, cacheRoot, maxPixelSize: 128);
        Assert.NotNull(updatedPreview);
        Assert.NotEqual(firstPreview, updatedPreview);
        Assert.True(File.Exists(updatedPreview));

        // No stray .tmp files left behind in shell-icons cache folder.
        Assert.Empty(Directory.GetFiles(Path.Combine(cacheRoot, "shell-icons"), "*.tmp"));
    }

    [Fact]
    public async Task TryExtractShellPreviewWithKindAsync_DistinguishesThumbnailAndIconCachePaths()
    {
        using var dir = new TempDirectory();
        string cacheRoot = dir.FilePath("cache");

        // Invalid, missing, or canceled inputs return null cleanly.
        Assert.Null(await _service.TryExtractShellPreviewWithKindAsync("", cacheRoot));
        Assert.Null(await _service.TryExtractShellPreviewWithKindAsync(dir.FilePath("missing.bin"), cacheRoot));
        Assert.Null(await _service.TryExtractShellPreviewWithKindAsync(
            dir.CreateFile("canceled.bin"), cacheRoot, 128, new CancellationToken(true)));

        // Verify deterministic cache filename suffixes for Thumbnail vs Icon.
        string sampleFile = dir.CreateFile("report.localsendshelf_unknown_ext");
        var info = new FileInfo(sampleFile);
        string expectedThumbPath = FileSafetyService.BuildShellPreviewCachePath(
            sampleFile, info.Length, info.LastWriteTimeUtc.Ticks, cacheRoot, 128, ShellPreviewKind.Thumbnail);
        string expectedIconPath = FileSafetyService.BuildShellPreviewCachePath(
            sampleFile, info.Length, info.LastWriteTimeUtc.Ticks, cacheRoot, 128, ShellPreviewKind.Icon);

        Assert.EndsWith("_thumb.png", expectedThumbPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("_icon.png", expectedIconPath, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(expectedThumbPath, expectedIconPath);

        // Unknown extension has no Shell thumbnail provider -> falls back to system icon (_icon.png).
        ShellPreviewResult? iconResult = await _service.TryExtractShellPreviewWithKindAsync(sampleFile, cacheRoot, 128);
        Assert.NotNull(iconResult);
        Assert.Equal(ShellPreviewKind.Icon, iconResult.Kind);
        Assert.Equal(expectedIconPath, iconResult.PreviewPath);
        Assert.True(File.Exists(iconResult.PreviewPath));

        // Legacy TryExtractShellPreviewAsync delegates and returns the exact same path.
        string? legacyPath = await _service.TryExtractShellPreviewAsync(sampleFile, cacheRoot, 128);
        Assert.Equal(iconResult.PreviewPath, legacyPath);

        // Pre-populated _thumb.png cache hit returns ShellPreviewKind.Thumbnail.
        string thumbFile = dir.CreateFile("pre_cached_video.mp4");
        var thumbInfo = new FileInfo(thumbFile);
        string preCachedThumbPath = FileSafetyService.BuildShellPreviewCachePath(
            thumbFile, thumbInfo.Length, thumbInfo.LastWriteTimeUtc.Ticks, cacheRoot, 128, ShellPreviewKind.Thumbnail);
        Directory.CreateDirectory(Path.GetDirectoryName(preCachedThumbPath)!);
        File.WriteAllBytes(preCachedThumbPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        ShellPreviewResult? cachedThumbResult = await _service.TryExtractShellPreviewWithKindAsync(thumbFile, cacheRoot, 128);
        Assert.NotNull(cachedThumbResult);
        Assert.Equal(ShellPreviewKind.Thumbnail, cachedThumbResult.Kind);
        Assert.Equal(preCachedThumbPath, cachedThumbResult.PreviewPath);

        // Real PNG file typically extracts a true Shell thumbnail (_thumb.png) or falls back cleanly to _icon.png.
        string realPng = dir.FilePath("preview_source.png");
        var sampleBitmap = BitmapSource.Create(
            32, 32, 96, 96, PixelFormats.Bgra32, null, Enumerable.Repeat((byte)0xCC, 32 * 32 * 4).ToArray(), 32 * 4);
        using (var fs = File.Create(realPng))
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(sampleBitmap));
            encoder.Save(fs);
        }

        ShellPreviewResult? pngResult = await _service.TryExtractShellPreviewWithKindAsync(realPng, cacheRoot, 128);
        Assert.NotNull(pngResult);
        Assert.True(File.Exists(pngResult.PreviewPath));
        string expectedSuffix = pngResult.Kind == ShellPreviewKind.Thumbnail ? "_thumb.png" : "_icon.png";
        Assert.EndsWith(expectedSuffix, pngResult.PreviewPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateBitmapSourceFrom32bppDib_PreservesAlphaAndFallsBackToBgr32WhenAllAlphaZero()
    {
        // Case 1: 2x2 BGRA buffer containing transparent (A=0), semi-transparent (A=128), and opaque (A=255) pixels.
        byte[] alphaPixels =
        [
            0, 0, 0, 0,          // (0,0) fully transparent
            255, 128, 64, 128,   // (1,0) semi-transparent
            10, 20, 30, 255,     // (0,1) opaque
            0, 0, 0, 0           // (1,1) fully transparent
        ];

        BitmapSource bgra = FileSafetyService.CreateBitmapSourceFrom32bppDib(2, 2, alphaPixels);
        Assert.True(bgra.IsFrozen);
        Assert.Equal(PixelFormats.Bgra32, bgra.Format);
        Assert.Equal(2, bgra.PixelWidth);
        Assert.Equal(2, bgra.PixelHeight);

        byte[] readBackAlpha = new byte[alphaPixels.Length];
        bgra.CopyPixels(readBackAlpha, 2 * 4, 0);
        Assert.Equal(alphaPixels, readBackAlpha);

        // Case 2: 2x2 32bpp DIB where all alpha bytes are 0 -> safely falls back to opaque Bgr32.
        byte[] zeroAlphaPixels =
        [
            11, 22, 33, 0,
            44, 55, 66, 0,
            77, 88, 99, 0,
            100, 110, 120, 0
        ];

        BitmapSource bgr = FileSafetyService.CreateBitmapSourceFrom32bppDib(2, 2, zeroAlphaPixels);
        Assert.True(bgr.IsFrozen);
        Assert.Equal(PixelFormats.Bgr32, bgr.Format);
        Assert.Equal(2, bgr.PixelWidth);
        Assert.Equal(2, bgr.PixelHeight);

        byte[] readBackBgr = new byte[zeroAlphaPixels.Length];
        bgr.CopyPixels(readBackBgr, 2 * 4, 0);
        Assert.Equal(11, readBackBgr[0]);
        Assert.Equal(22, readBackBgr[1]);
        Assert.Equal(33, readBackBgr[2]);
        Assert.Equal(100, readBackBgr[12]);
        Assert.Equal(110, readBackBgr[13]);
        Assert.Equal(120, readBackBgr[14]);
    }

    [Fact]
    public void ConvertHBitmapToBitmapSource_Preserves32bppAlphaFromRealHBitmap()
    {
        using var drawingBitmap = new global::System.Drawing.Bitmap(4, 4, global::System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        drawingBitmap.SetPixel(0, 0, global::System.Drawing.Color.FromArgb(0, 0, 0, 0));
        drawingBitmap.SetPixel(1, 0, global::System.Drawing.Color.FromArgb(160, 40, 120, 220));
        drawingBitmap.SetPixel(2, 0, global::System.Drawing.Color.FromArgb(255, 255, 255, 255));

        nint hBitmap = drawingBitmap.GetHbitmap(global::System.Drawing.Color.FromArgb(0, 0, 0, 0));
        try
        {
            BitmapSource converted = FileSafetyService.ConvertHBitmapToBitmapSource(hBitmap);
            Assert.True(converted.IsFrozen);
            Assert.Equal(PixelFormats.Bgra32, converted.Format);
            Assert.Equal(4, converted.PixelWidth);
            Assert.Equal(4, converted.PixelHeight);

            byte[] pixels = new byte[4 * 4 * 4];
            converted.CopyPixels(pixels, 4 * 4, 0);
            Assert.Equal(0, pixels[3]);   // (0,0) alpha stays transparent
            Assert.Equal(160, pixels[7]); // (1,0) alpha preserved
            Assert.Equal(255, pixels[11]); // (2,0) opaque alpha preserved
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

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
