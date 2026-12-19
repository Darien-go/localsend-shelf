using System.Buffers.Binary;
using ImageMagick;
using Xunit;

namespace LocalSendShelf.Image.Tests;

public sealed class ImagePipelineServiceTests : IDisposable
{
    private readonly DirectoryInfo _sandbox = Directory.CreateTempSubdirectory("shelf-image-");
    private readonly ImagePipelineService _service;
    private string Cache => Path.Combine(_sandbox.FullName, "cache");

    public ImagePipelineServiceTests() => _service = new ImagePipelineService(Cache);
    public void Dispose() => _sandbox.Delete(recursive: true);

    [Fact]
    public async Task InvalidHeader_FailsDuringProbeForAllDecodePaths_WithoutCacheFiles()
    {
        string path = Path.Combine(_sandbox.FullName, "forged.heic");
        File.WriteAllBytes(path, [137, 80, 78, 71, 13, 10, 26, 10]); // PNG signature without a header.

        var thumbnail = await Assert.ThrowsAsync<InvalidDataException>(() => _service.GetOrCreateThumbnailAsync(path));
        var conversion = await Assert.ThrowsAsync<InvalidDataException>(() => _service.EnsureCompatibleFileAsync(path));
        var clipboard = await Assert.ThrowsAsync<InvalidDataException>(() => _service.RenderClipboardPngBytesAsync(path));

        Assert.All(new[] { thumbnail, conversion, clipboard },
            error => Assert.IsAssignableFrom<MagickException>(error.InnerException));
        Assert.Empty(Directory.EnumerateFiles(Cache, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(16, 0)]
    [InlineData(10_001, 10_000)]
    [InlineData(25_001, 1)]
    [InlineData(1, 25_001)]
    public async Task Thumbnail_RejectsInvalidDimensionsBeforeJpegDownsampling(ushort width, ushort height)
    {
        string path = CreateJpeg("invalid.jpg", 16, 16);
        byte[] jpeg = File.ReadAllBytes(path);
        // Patch the baseline JPEG frame header without allocating the declared pixels.
        int frame = jpeg.AsSpan().IndexOf(new byte[] { 0xff, 0xc0 });
        Assert.True(frame >= 0);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 5), height);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 7), width);
        File.WriteAllBytes(path, jpeg);

        await Assert.ThrowsAsync<InvalidDataException>(() => _service.GetOrCreateThumbnailAsync(path, 16));
        Assert.Empty(Directory.EnumerateFiles(Cache, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(4032, 3024)]
    [InlineData(8064, 6048)]
    public async Task Thumbnail_HasFullResolutionMetadata_AndHitsDiskCacheAcrossInstances(int width, int height)
    {
        string path = CreateJpeg("large.JPG", (uint)width, (uint)height);
        var first = await _service.GetOrCreateThumbnailAsync(path);
        Assert.Equal((width, height), (first.OriginalWidth, first.OriginalHeight));
        Assert.False(first.UsedFallbackDecoder);
        Assert.Equal(Path.Combine(Cache, "thumbs"), Path.GetDirectoryName(first.ThumbnailPath));
        using var thumbnail = new MagickImage(first.ThumbnailPath);
        Assert.Equal(MagickFormat.Jpeg, thumbnail.Format);
        Assert.Equal((320u, 240u), (thumbnail.Width, thumbnail.Height));
        Assert.Equal(82u, thumbnail.Quality);

        var past = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(first.ThumbnailPath, past);
        File.SetLastAccessTimeUtc(first.ThumbnailPath, past);
        using var lockedSource = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var hit = await new ImagePipelineService(Cache).GetOrCreateThumbnailAsync(
            Path.Combine(_sandbox.FullName, ".", Path.GetFileName(path)));
        Assert.Equal(first, hit);
        Assert.Equal(past, File.GetLastWriteTimeUtc(hit.ThumbnailPath));
        Assert.True(File.GetLastAccessTimeUtc(hit.ThumbnailPath) > past);
    }

    [Fact]
    public async Task RightTopExif_RotatesBothThumbnailAndClipboard()
    {
        string path = CreateJpeg("portrait.jpg", 2048, 1024, OrientationType.RightTop);
        Assert.Equal(OrientationType.RightTop, new MagickImageInfo(path).Orientation);
        var result = await _service.GetOrCreateThumbnailAsync(path, 160);
        Assert.Equal((1024, 2048), (result.OriginalWidth, result.OriginalHeight));
        using var thumb = new MagickImage(result.ThumbnailPath);
        Assert.Equal((80u, 160u), (thumb.Width, thumb.Height));
        Assert.Equal(result, await _service.GetOrCreateThumbnailAsync(path, 160));

        byte[] bytes = await _service.RenderClipboardPngBytesAsync(path);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        using var clipboard = new MagickImage(bytes);
        Assert.Equal(MagickFormat.Png, clipboard.Format);
        Assert.Equal((1024u, 2048u), (clipboard.Width, clipboard.Height));
    }

    [Fact]
    public async Task AppleRgb_IsConvertedToSrgb_AndSmallImagesAreNotEnlarged()
    {
        string path = Path.Combine(_sandbox.FullName, "color.png");
        using var source = new MagickImage(new MagickColor("#A55B30"), 80, 64);
        source.SetProfile(ColorProfiles.AppleRGB);
        source.Write(path);
        var result = await _service.GetOrCreateThumbnailAsync(path);
        using var image = new MagickImage(result.ThumbnailPath);
        Assert.Equal((80u, 64u), (image.Width, image.Height));
        Assert.Equal(ColorProfiles.SRGB.ToByteArray(), image.GetColorProfile()?.ToByteArray());

        using var png = new MagickImage(await _service.RenderClipboardPngBytesAsync(path));
        Assert.Equal(ColorSpace.sRGB, png.ColorSpace);
        using var expected = new MagickImage(path);
        Assert.True(expected.TransformColorSpace(ColorProfiles.SRGB));
        Assert.Equal(0, expected.Compare(png, ErrorMetric.Absolute));
    }

    [Fact]
    public async Task ThumbnailKey_SeparatesSizePathTimestampAndLength()
    {
        string path = CreateJpeg("one.jpg");
        string copy = Path.Combine(_sandbox.FullName, "two.jpg");
        File.Copy(path, copy);
        var first = await _service.GetOrCreateThumbnailAsync(path);
        var otherSize = await _service.GetOrCreateThumbnailAsync(path, 42);
        var otherFile = await _service.GetOrCreateThumbnailAsync(copy);
        var changedTime = File.GetLastWriteTimeUtc(path).AddMinutes(-1);
        File.SetLastWriteTimeUtc(path, changedTime);
        var otherTime = await _service.GetOrCreateThumbnailAsync(path);
        File.AppendAllText(path, "padding");
        File.SetLastWriteTimeUtc(path, changedTime);
        var otherLength = await _service.GetOrCreateThumbnailAsync(path);
        var results = new[] { first, otherSize, otherFile, otherTime, otherLength };
        Assert.Equal(5, results.Select(x => x.ThumbnailPath).Distinct().Count());
    }

    [Fact]
    public async Task CompatibleFile_NonHeicRequiresExistingFileAndReturnsExactPath()
    {
        string path = CreateJpeg("photo.jpg");
        string original = Path.Combine(_sandbox.FullName, ".", Path.GetFileName(path));
        Assert.Equal(original, await _service.EnsureCompatibleFileAsync(original));
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => _service.EnsureCompatibleFileAsync(path));
    }

    [Theory]
    [InlineData("heic", 1, 60)]
    [InlineData("HEIF", 150, 100)]
    public async Task CompatibleFile_ConvertsHeicAndReusesClampedQuality(string ext, int requested, int expected)
    {
        string path = Path.Combine(_sandbox.FullName, $"旅途 01.{ext}");
        // Synthetic 128x64 RGB fixture encoded with libheif. Magick.NET only decodes HEIC.
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), path);
        Assert.True(new MagickImageInfo(path).Format is MagickFormat.Heic or MagickFormat.Heif);
        string jpeg = await _service.EnsureCompatibleFileAsync(path, requested);
        Assert.Equal(Path.Combine(Cache, "converted"), Path.GetDirectoryName(jpeg));
        Assert.StartsWith("旅途 01_", Path.GetFileName(jpeg));
        Assert.Equal(".jpg", Path.GetExtension(jpeg));
        using var image = new MagickImage(jpeg);
        Assert.Equal(MagickFormat.Jpeg, image.Format);
        Assert.Equal((128u, 64u), (image.Width, image.Height));
        Assert.Equal((uint)expected, image.Quality);
        Assert.Equal(ColorProfiles.SRGB.ToByteArray(), image.GetColorProfile()?.ToByteArray());
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(jpeg, await _service.EnsureCompatibleFileAsync(path, expected));
        Assert.NotEqual(jpeg, await _service.EnsureCompatibleFileAsync(path));
    }

    [Theory]
    [InlineData("heic")]
    [InlineData("jpg")]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("bmp")]
    [InlineData("gif")]
    public async Task StaticImage_ProducesFullResolutionClipboardAndScaledThumbnail(string extension)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "coral.heic");
        if (extension != "heic")
        {
            path = Path.Combine(_sandbox.FullName, $"static.{extension}");
            using var source = new MagickImage(MagickColors.Coral, 128, 64);
            source.Write(path);
        }

        var header = new MagickImageInfo(path);
        Assert.Equal((128u, 64u), (header.Width, header.Height));
        var result = await _service.GetOrCreateThumbnailAsync(path, 64);
        Assert.Equal((128, 64), (result.OriginalWidth, result.OriginalHeight));
        using var thumbnail = new MagickImage(result.ThumbnailPath);
        Assert.Equal((64u, 32u), (thumbnail.Width, thumbnail.Height));
        using var clipboard = new MagickImage(await _service.RenderClipboardPngBytesAsync(path));
        Assert.Equal(MagickFormat.Png, clipboard.Format);
        Assert.Equal((128u, 64u), (clipboard.Width, clipboard.Height));
    }

    [Fact]
    public async Task ConcurrentThumbnails_ForTwentyFilesAndRepeatedKeys_AreCompleteAndDistinct()
    {
        var files = Enumerable.Range(0, 20).Select(i => CreateJpeg($"{i}.jpg", 640, 480)).ToArray();
        var tasks = files.SelectMany(path => Enumerable.Range(0, 3)
            .Select(_ => _service.GetOrCreateThumbnailAsync(path, 120))).ToArray();
        var sweep = _service.PurgeExpiredCacheAsync(long.MaxValue, TimeSpan.FromDays(1));
        var results = await Task.WhenAll(tasks);
        await sweep;
        Assert.Equal(20, results.Select(result => result.ThumbnailPath).Distinct().Count());
        foreach (var group in results.Chunk(3))
        {
            Assert.All(group, result => Assert.Equal(group[0], result));
            using var image = new MagickImage(group[0].ThumbnailPath);
            Assert.Equal((120u, 90u), (image.Width, image.Height));
        }
        Assert.Equal(20, Directory.GetFiles(Path.Combine(Cache, "thumbs")).Length);
    }

    [Fact]
    public async Task FailedAtomicReplacement_LeavesNoTemporaryFile_AndCanBeRetried()
    {
        string source = CreateJpeg("atomic.jpg");
        var result = await _service.GetOrCreateThumbnailAsync(source);
        File.WriteAllBytes(result.ThumbnailPath, []);
        using (File.Open(result.ThumbnailPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = await Record.ExceptionAsync(() => _service.GetOrCreateThumbnailAsync(source));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }

        Assert.Equal(0, new FileInfo(result.ThumbnailPath).Length);
        Assert.Empty(Directory.EnumerateFiles(Cache, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(result, await _service.GetOrCreateThumbnailAsync(source));
        using var image = new MagickImage(result.ThumbnailPath);
        Assert.Equal(MagickFormat.Jpeg, image.Format);
    }

    [Fact]
    public async Task Purge_DeletesExpiredEntriesAndOrphans_WithoutFollowingOtherPaths()
    {
        string expired = CreateEntry("thumbs", "expired.jpg");
        string fresh = CreateEntry("converted", "fresh.jpg");
        string orphan = CreateEntry("converted", "abandoned.tmp");
        string locked = CreateEntry("thumbs", "in-use.tmp");
        string other = CreateEntry("elsewhere", "keep.tmp");
        string nested = CreateEntry(Path.Combine("thumbs", "nested"), "keep.tmp");
        string outside = CreateJpeg("source.jpg");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(outside, DateTime.UtcNow.AddDays(-2));

        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            await _service.PurgeExpiredCacheAsync(long.MaxValue, TimeSpan.FromDays(1));

        Assert.False(File.Exists(expired));
        Assert.False(File.Exists(orphan));
        Assert.All(new[] { fresh, locked, other, nested, outside }, path => Assert.True(File.Exists(path)));

        await _service.PurgeExpiredCacheAsync(0, TimeSpan.MaxValue);
        Assert.False(File.Exists(locked));
        Assert.False(File.Exists(fresh));
        Assert.All(new[] { other, nested, outside }, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task Purge_EvictsLeastRecentlyAccessedAcrossBothDirectories_UntilAtBudget()
    {
        string recent = CreateEntry("thumbs", "recent.jpg");
        string oldest = CreateEntry("converted", "oldest.jpg");
        string middle = CreateEntry("converted", "middle.jpg");
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(recent, now.AddHours(-5));
        File.SetLastAccessTimeUtc(oldest, now.AddHours(-3));
        File.SetLastAccessTimeUtc(middle, now.AddHours(-2));
        File.SetLastAccessTimeUtc(recent, now.AddHours(-1));

        await _service.PurgeExpiredCacheAsync(20, TimeSpan.FromDays(1));
        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(middle));
        Assert.True(File.Exists(recent));

        await _service.PurgeExpiredCacheAsync(19, TimeSpan.FromDays(1));
        Assert.False(File.Exists(middle));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public async Task CancelledAndFailedRequests_DoNotPoisonSubsequentCalls()
    {
        string path = CreateJpeg("retry.jpg");
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.GetOrCreateThumbnailAsync(path, ct: cancelled));
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => _service.GetOrCreateThumbnailAsync(path));

        var result = await _service.GetOrCreateThumbnailAsync(path);
        Assert.True(File.Exists(result.ThumbnailPath));
        Assert.Empty(Directory.EnumerateFiles(Cache, "*.tmp", SearchOption.AllDirectories));
    }

    private string CreateEntry(string directory, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Cache, directory));
        string path = Path.Combine(folder.FullName, name);
        File.WriteAllBytes(path, new byte[10]);
        return path;
    }

    private string CreateJpeg(string name, uint width = 400, uint height = 300,
        OrientationType orientation = OrientationType.TopLeft)
    {
        string path = Path.Combine(_sandbox.FullName, name);
        using var image = new MagickImage(MagickColors.SeaGreen, width, height);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)orientation);
        image.SetProfile(exif);
        image.Orientation = orientation;
        image.Write(path, MagickFormat.Jpeg);
        return path;
    }
}
