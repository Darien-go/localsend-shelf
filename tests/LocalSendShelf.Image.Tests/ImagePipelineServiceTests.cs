using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

        await Assert.ThrowsAsync<InvalidDataException>(() => _service.GetOrCreateThumbnailAsync(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.EnsureCompatibleFileAsync(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.RenderClipboardPngBytesAsync(path));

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
        string path = CreateJpeg("large.JPG", width, height);
        var first = await _service.GetOrCreateThumbnailAsync(path);
        Assert.Equal((width, height), (first.OriginalWidth, first.OriginalHeight));
        Assert.False(first.UsedFallbackDecoder);
        Assert.Equal(Path.Combine(Cache, "thumbs"), Path.GetDirectoryName(first.ThumbnailPath));

        var (format, thumbW, thumbH, hasSrgb) = InspectEncodedImage(File.ReadAllBytes(first.ThumbnailPath));
        Assert.Equal("jpeg", format);
        Assert.Equal((320, 240), (thumbW, thumbH));
        Assert.True(hasSrgb);
        Assert.True(JpegMetadataCodec.TryReadDimensions(first.ThumbnailPath, out int comW, out int comH));
        Assert.Equal((width, height), (comW, comH));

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
        // Create an asymmetric 2048x1024 JPEG (left half bright red, right half bright blue) tagged Orientation=6 (RightTop).
        // After 90 deg CW rotation, dimensions become 1024x2048 with top half red and bottom half blue.
        string path = CreateAsymmetricJpeg("portrait.jpg", 2048, 1024, orientation: 6);
        var result = await _service.GetOrCreateThumbnailAsync(path, 160);
        Assert.Equal((1024, 2048), (result.OriginalWidth, result.OriginalHeight));

        byte[] thumbBytes = File.ReadAllBytes(result.ThumbnailPath);
        var (thumbFormat, thumbW, thumbH, _) = InspectEncodedImage(thumbBytes);
        Assert.Equal("jpeg", thumbFormat);
        Assert.Equal((80, 160), (thumbW, thumbH));
        Assert.Equal(result, await _service.GetOrCreateThumbnailAsync(path, 160));

        // Verify top pixel is red-dominant and bottom pixel is blue-dominant after 90 CW rotation.
        var (topR, _, topB) = SamplePixelRgb(thumbBytes, 40, 20);
        var (botR, _, botB) = SamplePixelRgb(thumbBytes, 40, 140);
        Assert.True(topR > 200 && topB < 50, $"Expected red top pixel after rotation, got R={topR}, B={topB}");
        Assert.True(botB > 200 && botR < 50, $"Expected blue bottom pixel after rotation, got R={botR}, B={botB}");

        byte[] bytes = await _service.RenderClipboardPngBytesAsync(path);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        var (clipFormat, clipW, clipH, _) = InspectEncodedImage(bytes);
        Assert.Equal("png", clipFormat);
        Assert.Equal((1024, 2048), (clipW, clipH));
        var (clipTopR, _, clipTopB) = SamplePixelRgb(bytes, 512, 100);
        var (clipBotR, _, clipBotB) = SamplePixelRgb(bytes, 512, 1900);
        Assert.True(clipTopR > 200 && clipTopB < 50);
        Assert.True(clipBotB > 200 && clipBotR < 50);
    }

    [Fact]
    public async Task AppleRgb_IsConvertedToSrgb_AndSmallImagesAreNotEnlarged()
    {
        byte[] appleRgbIcc = CreateAppleRgbIccProfile();
        string path = Path.Combine(_sandbox.FullName, "color.png");
        File.WriteAllBytes(path, CreateSolidPngWithIcc(80, 64, 0xA5, 0x5B, 0x30, appleRgbIcc));

        var result = await _service.GetOrCreateThumbnailAsync(path);
        Assert.Equal((80, 64), (result.OriginalWidth, result.OriginalHeight));

        byte[] thumbBytes = File.ReadAllBytes(result.ThumbnailPath);
        var (thumbFormat, thumbW, thumbH, thumbHasSrgb) = InspectEncodedImage(thumbBytes);
        Assert.Equal("jpeg", thumbFormat);
        Assert.Equal((80, 64), (thumbW, thumbH));
        Assert.True(thumbHasSrgb);

        byte[] pngBytes = await _service.RenderClipboardPngBytesAsync(path);
        var (pngFormat, pngW, pngH, pngHasSrgb) = InspectEncodedImage(pngBytes);
        Assert.Equal("png", pngFormat);
        Assert.Equal((80, 64), (pngW, pngH));
        Assert.True(pngHasSrgb);

        // Compute expected sRGB conversion via WIC reference (single conversion) AND analytical AppleRGB->sRGB (~183, 112, 65).
        var (expR, expG, expB) = ComputeReferenceSrgbRgb(path);
        var (actR, actG, actB) = SamplePixelRgb(pngBytes, 40, 32);
        Assert.Equal((expR, expG, expB), (actR, actG, actB));
        Assert.InRange(Math.Abs(actR - 183), 0, 2);
        Assert.InRange(Math.Abs(actG - 112), 0, 2);
        Assert.InRange(Math.Abs(actB - 65), 0, 2);

        // Also verify thumbnail pixels match sRGB (no double-conversion, no missed conversion).
        var (thumbR, thumbG, thumbB) = SamplePixelRgb(thumbBytes, 40, 32);
        Assert.InRange(Math.Abs(thumbR - expR), 0, 3);
        Assert.InRange(Math.Abs(thumbG - expG), 0, 3);
        Assert.InRange(Math.Abs(thumbB - expB), 0, 3);
    }

    [Fact]
    public async Task DownsampledAppleRgbJpeg_ConvertsColorOnceToSrgb()
    {
        byte[] appleRgbIcc = CreateAppleRgbIccProfile();
        var appleCtx = WicImageCodec.TryCreateColorContextFromIccBytes(appleRgbIcc);
        Assert.NotNull(appleCtx);

        string path = Path.Combine(_sandbox.FullName, "large-apple.jpg");
        var bmp = CreateSolidBitmap(640, 480, 0xA5, 0x5B, 0x30);
        var enc = new JpegBitmapEncoder { QualityLevel = 95 };
        enc.Frames.Add(BitmapFrame.Create(bmp, null, null, new ReadOnlyCollection<ColorContext>([appleCtx!])));
        using (var fs = File.Create(path))
            enc.Save(fs);

        var thumb = await _service.GetOrCreateThumbnailAsync(path, 160);
        Assert.Equal((640, 480), (thumb.OriginalWidth, thumb.OriginalHeight));
        byte[] thumbBytes = File.ReadAllBytes(thumb.ThumbnailPath);
        var (_, thumbW, thumbH, hasSrgb) = InspectEncodedImage(thumbBytes);
        Assert.Equal((160, 120), (thumbW, thumbH));
        Assert.True(hasSrgb);

        var (r, g, b) = SamplePixelRgb(thumbBytes, 80, 60);
        Assert.InRange(Math.Abs(r - 183), 0, 4);
        Assert.InRange(Math.Abs(g - 112), 0, 4);
        Assert.InRange(Math.Abs(b - 65), 0, 4);
    }

    [Fact]
    public async Task CorruptIccProfile_DegradesSafelyToSrgb_WithoutCrashing()
    {
        string path = Path.Combine(_sandbox.FullName, "corrupt-icc.png");
        byte[] badIcc = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        File.WriteAllBytes(path, CreateSolidPngWithIcc(64, 48, 0x20, 0x90, 0xD0, badIcc));

        var thumb = await _service.GetOrCreateThumbnailAsync(path, 32);
        Assert.Equal((64, 48), (thumb.OriginalWidth, thumb.OriginalHeight));
        var (thumbFormat, thumbW, thumbH, thumbHasSrgb) = InspectEncodedImage(File.ReadAllBytes(thumb.ThumbnailPath));
        Assert.Equal("jpeg", thumbFormat);
        Assert.Equal((32, 24), (thumbW, thumbH));
        Assert.True(thumbHasSrgb);

        byte[] clipPng = await _service.RenderClipboardPngBytesAsync(path);
        var (clipFormat, clipW, clipH, _) = InspectEncodedImage(clipPng);
        Assert.Equal("png", clipFormat);
        Assert.Equal((64, 48), (clipW, clipH));
        Assert.Equal((0x20, 0x90, 0xD0), SamplePixelRgb(clipPng, 10, 10));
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
        // Synthetic 128x64 Coral RGB fixture encoded with libheif.
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), path);
        string jpeg = await _service.EnsureCompatibleFileAsync(path, requested);
        Assert.Equal(Path.Combine(Cache, "converted"), Path.GetDirectoryName(jpeg));
        Assert.StartsWith("旅途 01_", Path.GetFileName(jpeg));
        Assert.Equal(".jpg", Path.GetExtension(jpeg));

        var (format, width, height, hasSrgb) = InspectEncodedImage(File.ReadAllBytes(jpeg));
        Assert.Equal("jpeg", format);
        Assert.Equal((128, 64), (width, height));
        Assert.True(hasSrgb);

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
        string path = extension == "heic"
            ? Path.Combine(AppContext.BaseDirectory, "coral.heic")
            : CreateStaticCoralImage($"static.{extension}", extension, 128, 64);

        var result = await _service.GetOrCreateThumbnailAsync(path, 64);
        Assert.Equal((128, 64), (result.OriginalWidth, result.OriginalHeight));

        var (thumbFormat, thumbW, thumbH, _) = InspectEncodedImage(File.ReadAllBytes(result.ThumbnailPath));
        Assert.Equal("jpeg", thumbFormat);
        Assert.Equal((64, 32), (thumbW, thumbH));

        byte[] clipBytes = await _service.RenderClipboardPngBytesAsync(path);
        var (clipFormat, clipW, clipH, _) = InspectEncodedImage(clipBytes);
        Assert.Equal("png", clipFormat);
        Assert.Equal((128, 64), (clipW, clipH));
    }

    [Fact]
    public async Task HeicFallbackDecoder_DecodesCoralHeic_ForThumbnailCompatibleFileAndClipboard()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string path = Path.Combine(_sandbox.FullName, "fallback.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), path);

        var thumb = await fallbackService.GetOrCreateThumbnailAsync(path, 64);
        Assert.True(thumb.UsedFallbackDecoder);
        Assert.Equal((128, 64), (thumb.OriginalWidth, thumb.OriginalHeight));

        byte[] thumbBytes = File.ReadAllBytes(thumb.ThumbnailPath);
        var (thumbFormat, thumbW, thumbH, thumbHasSrgb) = InspectEncodedImage(thumbBytes);
        Assert.Equal("jpeg", thumbFormat);
        Assert.Equal((64, 32), (thumbW, thumbH));
        Assert.True(thumbHasSrgb);
        var (tr, tg, tb) = SamplePixelRgb(thumbBytes, 32, 16);
        Assert.True(tr > 235 && tg is >= 110 and <= 145 && tb is >= 60 and <= 100,
            $"Expected Coral thumbnail pixel from Openize.HEIC fallback, got ({tr},{tg},{tb})");

        string compatiblePath = await fallbackService.EnsureCompatibleFileAsync(path, 92);
        byte[] compatibleBytes = File.ReadAllBytes(compatiblePath);
        var (compFormat, compW, compH, compHasSrgb) = InspectEncodedImage(compatibleBytes);
        Assert.Equal("jpeg", compFormat);
        Assert.Equal((128, 64), (compW, compH));
        Assert.True(compHasSrgb);

        byte[] clipBytes = await fallbackService.RenderClipboardPngBytesAsync(path);
        var (clipFormat, clipW, clipH, clipHasSrgb) = InspectEncodedImage(clipBytes);
        Assert.Equal("png", clipFormat);
        Assert.Equal((128, 64), (clipW, clipH));
        Assert.True(clipHasSrgb);
        var (cr, cg, cb) = SamplePixelRgb(clipBytes, 64, 32);
        Assert.True(cr > 245 && cg is >= 118 and <= 136 && cb is >= 70 and <= 90,
            $"Expected Coral PNG pixel from Openize.HEIC fallback, got ({cr},{cg},{cb})");
    }

    [Theory]
    [InlineData(25_001u, 1u)]
    [InlineData(10_001u, 10_000u)]
    [InlineData(0u, 64u)]
    public async Task HeicFallbackDecoder_RejectsOversizedOrZeroIspeBeforePixelDecode(uint width, uint height)
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        byte[] heic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));
        int ispeIdx = heic.AsSpan().IndexOf("ispe"u8);
        Assert.True(ispeIdx >= 0);
        BinaryPrimitives.WriteUInt32BigEndian(heic.AsSpan(ispeIdx + 8, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(heic.AsSpan(ispeIdx + 12, 4), height);

        string path = Path.Combine(_sandbox.FullName, $"bomb-{width}x{height}.heic");
        File.WriteAllBytes(path, heic);

        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.GetOrCreateThumbnailAsync(path, 64));
        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.EnsureCompatibleFileAsync(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.RenderClipboardPngBytesAsync(path));
        Assert.Empty(Directory.EnumerateFiles(Cache, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task HeicFallbackDecoder_RejectsForgedHeic_WithoutCacheFiles()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string path = Path.Combine(_sandbox.FullName, "forged-fallback.heic");
        File.WriteAllBytes(path, [137, 80, 78, 71, 13, 10, 26, 10]);

        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.GetOrCreateThumbnailAsync(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.EnsureCompatibleFileAsync(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.RenderClipboardPngBytesAsync(path));
        Assert.Empty(Directory.EnumerateFiles(Cache, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task HeicFallbackDecoder_AppliesIrotRotation_ForThumbnailAndClipboard()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string path = Path.Combine(_sandbox.FullName, "rotated.heic");
        File.WriteAllBytes(path, CreateRotatedCoralHeic(angleQuarterTurnsCcw: 1));

        var thumb = await fallbackService.GetOrCreateThumbnailAsync(path, 64);
        Assert.True(thumb.UsedFallbackDecoder);
        Assert.Equal((64, 128), (thumb.OriginalWidth, thumb.OriginalHeight));

        var (_, thumbW, thumbH, _) = InspectEncodedImage(File.ReadAllBytes(thumb.ThumbnailPath));
        Assert.Equal((32, 64), (thumbW, thumbH));

        byte[] clipBytes = await fallbackService.RenderClipboardPngBytesAsync(path);
        var (clipFormat, clipW, clipH, _) = InspectEncodedImage(clipBytes);
        Assert.Equal("png", clipFormat);
        Assert.Equal((64, 128), (clipW, clipH));
    }

    [Fact]
    public async Task HeicFallbackDecoder_ExtractsAndConvertsEmbeddedColrIccProfile()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        byte[] appleIcc = CreateAppleRgbIccProfile();
        byte[] heicWithIcc = CreateCoralHeicWithProfIcc(appleIcc);

        using (var ms = new MemoryStream(heicWithIcc))
        {
            byte[]? extracted = HeicFallbackDecoder.TryExtractIccProfile(ms);
            Assert.Equal(appleIcc, extracted);
        }

        string plainPath = Path.Combine(_sandbox.FullName, "plain-coral.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), plainPath);
        string iccPath = Path.Combine(_sandbox.FullName, "apple-coral.heic");
        File.WriteAllBytes(iccPath, heicWithIcc);

        byte[] plainPng = await fallbackService.RenderClipboardPngBytesAsync(plainPath);
        byte[] iccPng = await fallbackService.RenderClipboardPngBytesAsync(iccPath);

        var (pr, pg, pb) = SamplePixelRgb(plainPng, 64, 32);
        var (ir, ig, ib) = SamplePixelRgb(iccPng, 64, 32);
        // AppleRGB (gamma 1.8) mapped to sRGB noticeably lifts mid-tones (green & blue channels of Coral).
        Assert.True(ig > pg + 10 && ib > pb + 10,
            $"Expected AppleRGB colr ICC conversion to brighten Coral mid-tones: plain=({pr},{pg},{pb}), icc=({ir},{ig},{ib})");
    }

    [Fact]
    public async Task DamagedThumbnailCacheEntry_MissesAndRegeneratesSafely()
    {
        string source = CreateJpeg("recover.jpg", 400, 300);
        var first = await _service.GetOrCreateThumbnailAsync(source, 160);
        Assert.Equal((400, 300), (first.OriginalWidth, first.OriginalHeight));

        // Corrupt the cached JPEG so header walking fails.
        File.WriteAllBytes(first.ThumbnailPath, [0xFF, 0xD8, 0xFF, 0xFE, 0x00, 0x20, 0x34, 0x30]);

        var regenerated = await _service.GetOrCreateThumbnailAsync(source, 160);
        Assert.Equal(first, regenerated);
        var (format, w, h, _) = InspectEncodedImage(File.ReadAllBytes(regenerated.ThumbnailPath));
        Assert.Equal("jpeg", format);
        Assert.Equal((160, 120), (w, h));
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
            var (_, w, h, _) = InspectEncodedImage(File.ReadAllBytes(group[0].ThumbnailPath));
            Assert.Equal((120, 90), (w, h));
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
        var (format, _, _, _) = InspectEncodedImage(File.ReadAllBytes(result.ThumbnailPath));
        Assert.Equal("jpeg", format);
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

    private string CreateJpeg(string name, int width = 400, int height = 300, ushort orientation = 1)
    {
        string path = Path.Combine(_sandbox.FullName, name);
        var bmp = CreateSolidBitmap(width, height, 0x2E, 0x8B, 0x57); // SeaGreen
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("/app1/ifd/{ushort=274}", orientation);
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(bmp, null, metadata, null));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private string CreateAsymmetricJpeg(string name, int width, int height, ushort orientation)
    {
        string path = Path.Combine(_sandbox.FullName, name);
        byte[] pixels = new byte[width * height * 3];
        int halfWidth = width / 2;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 3;
            for (int x = 0; x < width; x++)
            {
                int idx = row + x * 3;
                if (x < halfWidth)
                {
                    pixels[idx] = 0;       // B
                    pixels[idx + 1] = 0;   // G
                    pixels[idx + 2] = 255; // R (left half red)
                }
                else
                {
                    pixels[idx] = 255;     // B (right half blue)
                    pixels[idx + 1] = 0;   // G
                    pixels[idx + 2] = 0;   // R
                }
            }
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("/app1/ifd/{ushort=274}", orientation);
        var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(bmp, null, metadata, null));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private string CreateStaticCoralImage(string name, string extension, int width, int height)
    {
        string path = Path.Combine(_sandbox.FullName, name);
        if (extension == "webp")
        {
            File.WriteAllBytes(path, CreateSolidWebP(width, height, 255, 127, 80));
            return path;
        }

        var bmp = CreateSolidBitmap(width, height, 255, 127, 80); // Coral
        BitmapEncoder encoder = extension switch
        {
            "jpg" or "jpeg" => new JpegBitmapEncoder { QualityLevel = 92 },
            "png" => new PngBitmapEncoder(),
            "bmp" => new BmpBitmapEncoder(),
            "gif" => new GifBitmapEncoder(),
            _ => throw new ArgumentOutOfRangeException(nameof(extension))
        };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private static BitmapSource CreateSolidBitmap(int width, int height, byte r, byte g, byte b)
    {
        byte[] pixels = new byte[width * height * 3];
        for (int i = 0; i < pixels.Length; i += 3)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
        bmp.Freeze();
        return bmp;
    }

    private static (string Format, int Width, int Height, bool HasSrgbProfile) InspectEncodedImage(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        string format = decoder switch
        {
            JpegBitmapDecoder => "jpeg",
            PngBitmapDecoder => "png",
            BmpBitmapDecoder => "bmp",
            GifBitmapDecoder => "gif",
            _ => decoder.GetType().Name
        };

        bool hasSrgb = false;
        if (frame.ColorContexts is { Count: > 0 } contexts)
        {
            byte[] expectedSrgb = ReadColorContextBytes(new ColorContext(PixelFormats.Bgra32));
            byte[] actualProfile = ReadColorContextBytes(contexts[0]);
            hasSrgb = actualProfile.SequenceEqual(expectedSrgb);
        }

        return (format, frame.PixelWidth, frame.PixelHeight, hasSrgb);
    }

    private static byte[] ReadColorContextBytes(ColorContext context)
    {
        using var stream = context.OpenProfileStream();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static (byte R, byte G, byte B) SamplePixelRgb(byte[] encodedImage, int x, int y)
    {
        using var ms = new MemoryStream(encodedImage);
        var decoder = BitmapDecoder.Create(
            ms,
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad);
        var converted = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        byte[] bgra = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), bgra, 4, 0);
        return (bgra[2], bgra[1], bgra[0]);
    }

    private static (byte R, byte G, byte B) ComputeReferenceSrgbRgb(string imagePath)
    {
        using var fs = File.OpenRead(imagePath);
        var decoder = BitmapDecoder.Create(
            fs,
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.DelayCreation,
            BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        var srgb = new ColorContext(PixelFormats.Bgra32);
        var converted = new ColorConvertedBitmap(frame, frame.ColorContexts![0], srgb, PixelFormats.Bgra32);
        byte[] bgra = new byte[4];
        converted.CopyPixels(new Int32Rect(0, 0, 1, 1), bgra, 4, 0);
        return (bgra[2], bgra[1], bgra[0]);
    }

    /// <summary>
    /// Create a clean-room minimal ICC v2.1 matrix/TRC profile matching AppleRGB (gamma 1.8, D65->D50 Bradford primaries).
    /// </summary>
    private static byte[] CreateAppleRgbIccProfile()
    {
        static uint S15Fixed16(double v) => (uint)(int)Math.Round(v * 65536.0);
        static byte[] MakeXyzTag(double x, double y, double z)
        {
            var buf = new byte[20];
            "XYZ "u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), S15Fixed16(x));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), S15Fixed16(y));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), S15Fixed16(z));
            return buf;
        }
        static byte[] MakeGammaCurvTag(double gamma)
        {
            var buf = new byte[14];
            "curv"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 1);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), (ushort)Math.Round(gamma * 256.0));
            return buf;
        }
        static byte[] MakeTextTag(string text)
        {
            byte[] ascii = Encoding.ASCII.GetBytes(text + "\0");
            var buf = new byte[8 + ascii.Length];
            "text"u8.CopyTo(buf);
            ascii.CopyTo(buf.AsSpan(8));
            return buf;
        }
        static byte[] MakeDescTag(string text)
        {
            byte[] ascii = Encoding.ASCII.GetBytes(text + "\0");
            var buf = new byte[12 + ascii.Length + 4 + 4 + 2 + 1 + 67];
            "desc"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), (uint)ascii.Length);
            ascii.CopyTo(buf.AsSpan(12));
            return buf;
        }

        var tags = new (string Sig, byte[] Data)[]
        {
            ("desc", MakeDescTag("AppleRGB Test")),
            ("cprt", MakeTextTag("Public Domain Test Profile")),
            ("wtpt", MakeXyzTag(0.95045, 1.00000, 1.08905)),
            ("rXYZ", MakeXyzTag(0.47557, 0.25516, 0.01846)),
            ("gXYZ", MakeXyzTag(0.33971, 0.67258, 0.11339)),
            ("bXYZ", MakeXyzTag(0.14893, 0.07227, 0.69304)),
            ("rTRC", MakeGammaCurvTag(1.8)),
            ("gTRC", MakeGammaCurvTag(1.8)),
            ("bTRC", MakeGammaCurvTag(1.8)),
        };

        int offset = 128 + 4 + tags.Length * 12;
        int totalSize = offset + tags.Sum(t => (t.Data.Length + 3) & ~3);
        var icc = new byte[totalSize];

        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(0, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(8, 4), 0x02100000);
        "mntr"u8.CopyTo(icc.AsSpan(12));
        "RGB "u8.CopyTo(icc.AsSpan(16));
        "XYZ "u8.CopyTo(icc.AsSpan(20));
        BinaryPrimitives.WriteUInt16BigEndian(icc.AsSpan(24, 2), 2024);
        BinaryPrimitives.WriteUInt16BigEndian(icc.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(icc.AsSpan(28, 2), 1);
        "acsp"u8.CopyTo(icc.AsSpan(36));
        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(68, 4), S15Fixed16(0.96420));
        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(72, 4), S15Fixed16(1.00000));
        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(76, 4), S15Fixed16(0.82491));

        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(128, 4), (uint)tags.Length);
        int cur = offset;
        for (int i = 0; i < tags.Length; i++)
        {
            int entry = 132 + i * 12;
            Encoding.ASCII.GetBytes(tags[i].Sig).CopyTo(icc.AsSpan(entry));
            BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(entry + 4, 4), (uint)cur);
            BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(entry + 8, 4), (uint)tags[i].Data.Length);
            tags[i].Data.CopyTo(icc.AsSpan(cur));
            cur += (tags[i].Data.Length + 3) & ~3;
        }
        return icc;
    }

    private static byte[] CreateSolidPngWithIcc(int width, int height, byte r, byte g, byte b, byte[] iccBytes)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 2; // RGB
        WritePngChunk(ms, "IHDR", ihdr);

        using (var iccp = new MemoryStream())
        {
            iccp.Write("AppleRGB\0"u8);
            iccp.WriteByte(0);
            using (var zlib = new ZLibStream(iccp, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(iccBytes, 0, iccBytes.Length);
            WritePngChunk(ms, "iCCP", iccp.ToArray());
        }

        byte[] rawRows = new byte[height * (1 + width * 3)];
        int stride = 1 + width * 3;
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * stride;
            rawRows[rowStart] = 0; // filter None
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + 1 + x * 3;
                rawRows[px] = r;
                rawRows[px + 1] = g;
                rawRows[px + 2] = b;
            }
        }

        using (var idat = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(rawRows, 0, rawRows.Length);
            WritePngChunk(ms, "IDAT", idat.ToArray());
        }

        WritePngChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static byte[] CreateSolidWebP(int width, int height, byte r, byte g, byte b)
    {
        ulong bits = 0;
        int bitCount = 0;
        var payload = new List<byte>();

        void WriteBits(int value, int count)
        {
            bits |= ((ulong)(uint)value) << bitCount;
            bitCount += count;
            while (bitCount >= 8)
            {
                payload.Add((byte)(bits & 0xFF));
                bits >>= 8;
                bitCount -= 8;
            }
        }

        void WriteSingleSymbolCode(int sym)
        {
            WriteBits(1, 1); // simple code
            WriteBits(0, 1); // 1 symbol
            if (sym <= 1)
            {
                WriteBits(0, 1);
                WriteBits(sym, 1);
            }
            else
            {
                WriteBits(1, 1);
                WriteBits(sym, 8);
            }
        }

        WriteBits(0, 1); // no transform
        WriteBits(0, 1); // no color cache
        WriteBits(0, 1); // no meta huffman
        WriteSingleSymbolCode(g);
        WriteSingleSymbolCode(r);
        WriteSingleSymbolCode(b);
        WriteSingleSymbolCode(255);
        WriteSingleSymbolCode(0);
        if (bitCount > 0)
            payload.Add((byte)(bits & 0xFF));

        int vp8lDataSize = 5 + payload.Count;
        int paddedVp8lSize = (vp8lDataSize + 1) & ~1;
        int riffSize = 4 + 8 + paddedVp8lSize;
        byte[] webp = new byte[8 + riffSize];
        "RIFF"u8.CopyTo(webp);
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(4, 4), (uint)riffSize);
        "WEBP"u8.CopyTo(webp.AsSpan(8));
        "VP8L"u8.CopyTo(webp.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(16, 4), (uint)vp8lDataSize);
        webp[20] = 0x2F;
        uint header = (uint)(width - 1) | ((uint)(height - 1) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(21, 4), header);
        payload.CopyTo(webp, 25);
        return webp;
    }

    private static byte[] CreateRotatedCoralHeic(byte angleQuarterTurnsCcw)
    {
        byte[] coral = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));
        int metaIdx = coral.AsSpan().IndexOf("meta"u8) - 4;
        int ilocIdx = coral.AsSpan().IndexOf("iloc"u8) - 4;
        int iprpIdx = coral.AsSpan().IndexOf("iprp"u8) - 4;
        int ipcoIdx = coral.AsSpan().IndexOf("ipco"u8) - 4;
        int ipmaIdx = coral.AsSpan().IndexOf("ipma"u8) - 4;
        int mdatIdx = coral.AsSpan().IndexOf("mdat"u8) - 4;
        int mdatData = mdatIdx + 8;

        var list = new List<byte>(coral);
        list[ipmaIdx + 18] = (byte)(list[ipmaIdx + 18] + 1);
        list.Insert(mdatIdx, 0x85); // essential property index 5
        list.InsertRange(ipmaIdx, new byte[] { 0, 0, 0, 9, (byte)'i', (byte)'r', (byte)'o', (byte)'t', angleQuarterTurnsCcw });

        AddBe32(list, metaIdx, 10);
        AddBe32(list, iprpIdx, 10);
        AddBe32(list, ipcoIdx, 9);
        AddBe32(list, ipmaIdx + 9, 1);
        PatchIlocDataOffset(list, coral, ilocIdx, mdatData, 10);
        return list.ToArray();
    }

    private static byte[] CreateCoralHeicWithProfIcc(byte[] iccBytes)
    {
        byte[] coral = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));
        int metaIdx = coral.AsSpan().IndexOf("meta"u8) - 4;
        int ilocIdx = coral.AsSpan().IndexOf("iloc"u8) - 4;
        int iprpIdx = coral.AsSpan().IndexOf("iprp"u8) - 4;
        int ipcoIdx = coral.AsSpan().IndexOf("ipco"u8) - 4;
        int colrIdx = coral.AsSpan().IndexOf("colr"u8) - 4;
        int mdatIdx = coral.AsSpan().IndexOf("mdat"u8) - 4;
        int mdatData = mdatIdx + 8;

        int oldColrSize = (int)BinaryPrimitives.ReadUInt32BigEndian(coral.AsSpan(colrIdx, 4));
        int newColrSize = 12 + iccBytes.Length;
        int delta = newColrSize - oldColrSize;

        byte[] newColr = new byte[newColrSize];
        BinaryPrimitives.WriteUInt32BigEndian(newColr.AsSpan(0, 4), (uint)newColrSize);
        "colr"u8.CopyTo(newColr.AsSpan(4));
        "prof"u8.CopyTo(newColr.AsSpan(8));
        iccBytes.CopyTo(newColr.AsSpan(12));

        var list = new List<byte>(coral.Length + delta);
        list.AddRange(coral.AsSpan(0, colrIdx));
        list.AddRange(newColr);
        list.AddRange(coral.AsSpan(colrIdx + oldColrSize));

        AddBe32(list, metaIdx, delta);
        AddBe32(list, iprpIdx, delta);
        AddBe32(list, ipcoIdx, delta);
        PatchIlocDataOffset(list, coral, ilocIdx, mdatData, delta);
        return list.ToArray();
    }

    private static void AddBe32(List<byte> buf, int idx, int delta)
    {
        Span<byte> tmp = stackalloc byte[4];
        for (int i = 0; i < 4; i++) tmp[i] = buf[idx + i];
        uint val = BinaryPrimitives.ReadUInt32BigEndian(tmp);
        BinaryPrimitives.WriteUInt32BigEndian(tmp, (uint)(val + delta));
        for (int i = 0; i < 4; i++) buf[idx + i] = tmp[i];
    }

    private static void PatchIlocDataOffset(List<byte> buf, byte[] original, int ilocIdx, int mdatData, int delta)
    {
        for (int i = ilocIdx; i < ilocIdx + 34 && i + 4 <= original.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(original.AsSpan(i, 4)) == (uint)mdatData)
            {
                AddBe32(buf, i, delta);
                return;
            }
        }
    }

    private static void WritePngChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);

        byte[] typeAndData = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type).CopyTo(typeAndData, 0);
        data.CopyTo(typeAndData.AsSpan(4));
        stream.Write(typeAndData, 0, typeAndData.Length);

        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, ComputeCrc32(typeAndData));
        stream.Write(crc);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
