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
        File.Move(final, temp);
        File.Move(temp, final);
        await Task.Delay(300);
        var arrival = Assert.Single(arrivals);
        Assert.Equal(final, arrival.FilePath);
        Assert.Equal(3, arrival.FileSizeBytes);
        watcher.Stop();
        Assert.Null(watcher.CurrentDirectory);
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
