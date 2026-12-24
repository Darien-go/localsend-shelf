using System.Collections.Concurrent;
using System.IO;
using LocalSendShelf.Core.Models;
using Xunit;

namespace LocalSendShelf.System.Tests;

public sealed class FileWatcherTests
{
    [Fact]
    public async Task Burst_DeliversEachOfOneHundredRenames()
    {
        using var dir = new TempDirectory();
        using var watcher = new FileWatcherService();
        var arrivals = new ConcurrentDictionary<string, int>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ImageArrived += (_, e) =>
        {
            arrivals.AddOrUpdate(e.FilePath, 1, (_, count) => count + 1);
            if (arrivals.Count == 100) ready.TrySetResult();
        };
        watcher.Start(dir.Root);
        for (int i = 0; i < 100; i++)
            File.Move(dir.CreateFile($"{i}.tmp"), dir.FilePath($"{i}.HEIC"));

        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 100; i++)
            Assert.Equal(1, arrivals[dir.FilePath($"{i}.HEIC")]);
    }

    [Fact]
    public async Task Rename_DeliversOnlyFinalSupportedImageOnce()
    {
        using var dir = new TempDirectory();
        using var watcher = new FileWatcherService();
        var arrivals = new ConcurrentQueue<FileArrivedEventArgs>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var final = dir.FilePath("手机照片.jpg");
        watcher.ImageArrived += (_, e) =>
        {
            arrivals.Enqueue(e);
            if (e.FilePath == final) ready.TrySetResult();
        };
        watcher.Start(dir.Root);
        Assert.Equal(dir.Root, watcher.CurrentDirectory);
        foreach (var name in new[] { "clip.mov", "doc.pdf", "pending.tmp", "photo.jpg.part", ".file.jpg", "~file.jpg" })
            dir.CreateFile(name);
        Directory.CreateDirectory(dir.FilePath("nested"));
        dir.CreateFile(@"nested\image.jpg");
        var hidden = dir.CreateFile("hidden.tmp");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        File.Move(hidden, dir.FilePath("hidden.jpg"));
        var temp = dir.CreateFile("incoming.tmp");
        await Task.Delay(250);
        Assert.Empty(arrivals);
        File.Move(temp, final);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        var arrival = Assert.Single(arrivals);
        Assert.Equal(final, arrival.FilePath);
        Assert.Equal(3, arrival.FileSizeBytes);
        watcher.Stop();
        Assert.Null(watcher.CurrentDirectory);
    }

    [Fact]
    public async Task Deleted_ClearsDedupeSoRestoredIdenticalFileRedelivers()
    {
        using var dir = new TempDirectory();
        using var watcher = new FileWatcherService();
        var arrivals = new ConcurrentQueue<FileArrivedEventArgs>();
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = dir.FilePath("restored.jpg");

        watcher.ImageArrived += (_, e) =>
        {
            if (!string.Equals(e.FilePath, target, StringComparison.OrdinalIgnoreCase))
                return;
            arrivals.Enqueue(e);
            if (arrivals.Count == 1) firstReady.TrySetResult();
            else if (arrivals.Count >= 2) secondReady.TrySetResult();
        };

        watcher.Start(dir.Root);
        byte[] content = [11, 22, 33, 44];
        var fixedWriteTime = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllBytes(target, content);
        File.SetLastWriteTimeUtc(target, fixedWriteTime);
        await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        File.Delete(target);
        await Task.Delay(150);

        // Simulate restoring the exact same file (same path, size, and last-write timestamp) from Recycle Bin.
        File.WriteAllBytes(target, content);
        File.SetLastWriteTimeUtc(target, fixedWriteTime);
        await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, arrivals.Count);
    }

    [Fact]
    public async Task RenamedAwayAndBack_ClearsDedupeSoReturnedIdenticalFileRedelivers()
    {
        using var dir = new TempDirectory();
        using var watcher = new FileWatcherService();
        var arrivals = new ConcurrentQueue<FileArrivedEventArgs>();
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = dir.FilePath("moved-back.jpg");
        var temp = dir.FilePath("moved-away.tmp");

        watcher.ImageArrived += (_, e) =>
        {
            if (!string.Equals(e.FilePath, target, StringComparison.OrdinalIgnoreCase))
                return;
            arrivals.Enqueue(e);
            if (arrivals.Count == 1) firstReady.TrySetResult();
            else if (arrivals.Count >= 2) secondReady.TrySetResult();
        };

        watcher.Start(dir.Root);
        dir.CreateFile("moved-back.jpg");
        await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

        File.Move(target, temp);
        await Task.Delay(100);
        File.Move(temp, target);

        await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, arrivals.Count);
    }

    [Fact]
    public async Task IncludeNonImageFiles_AllowsRegularFilesWhileFilteringTransferTemps()
    {
        using var dir = new TempDirectory();
        using var watcher = new FileWatcherService();
        watcher.SetIncludeNonImageFiles(true);

        var arrivals = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var expectedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pdf = dir.FilePath("report.pdf");
        var video = dir.FilePath("clip.mp4");

        watcher.ImageArrived += (_, e) =>
        {
            arrivals.AddOrUpdate(e.FilePath, 1, (_, c) => c + 1);
            if (arrivals.ContainsKey(pdf) && arrivals.ContainsKey(video))
                expectedReady.TrySetResult();
        };

        watcher.Start(dir.Root);
        foreach (var ignored in new[] { "pending.tmp", "video.mp4.part", "file.crdownload", "shortcut.lnk", "desktop.ini", "~temp.pdf", ".dot.pdf" })
            dir.CreateFile(ignored);

        dir.CreateFile("report.pdf");
        dir.CreateFile("clip.mp4");

        await expectedReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(250);

        Assert.Equal(2, arrivals.Count);
        Assert.Equal(1, arrivals[pdf]);
        Assert.Equal(1, arrivals[video]);
    }

    [Fact]
    public async Task Created_WaitsForWriterAndPositiveLength()
    {
        using var dir = new TempDirectory();
        using var watcher = new FileWatcherService();
        var ready = new TaskCompletionSource<FileArrivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ImageArrived += (_, e) => ready.TrySetResult(e);
        watcher.Start(dir.Root);
        var path = dir.FilePath("busy.HEIC");
        File.WriteAllBytes(path, []);
        await Task.Delay(200);
        Assert.False(ready.Task.IsCompleted);
        using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.WriteByte(1);
            writer.Flush();
            await Task.Delay(250);
            Assert.False(ready.Task.IsCompleted);
            writer.WriteByte(2);
        }
        var arrival = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, arrival.FileSizeBytes);
    }

    [Fact]
    public async Task Restart_CancelsOldPendingProbes()
    {
        using var first = new TempDirectory();
        using var second = new TempDirectory();
        using var watcher = new FileWatcherService();
        var arrivals = new ConcurrentQueue<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.ImageArrived += (_, e) =>
        {
            arrivals.Enqueue(e.FilePath);
            ready.TrySetResult();
        };
        watcher.Start(first.Root);
        using (var writer = File.Create(first.FilePath("old.png")))
        {
            writer.WriteByte(1);
            await Task.Delay(120);
            watcher.Start(second.Root);
        }
        var expected = second.CreateFile("new.png");
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);
        Assert.Equal(expected, Assert.Single(arrivals));
    }
}
