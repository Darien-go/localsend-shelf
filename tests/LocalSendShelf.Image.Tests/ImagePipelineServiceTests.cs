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

        string hashDir = Path.GetDirectoryName(jpeg)!;
        Assert.Equal(Path.Combine(Cache, "converted"), Path.GetDirectoryName(hashDir));
        Assert.Equal(32, Path.GetFileName(hashDir).Length);
        Assert.True(Path.GetFileName(hashDir).All(Uri.IsHexDigit));
        Assert.Equal("旅途 01.jpg", Path.GetFileName(jpeg));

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
    [InlineData("bmp")]
    [InlineData("gif")]
    public Task StaticImage_ProducesFullResolutionClipboardAndScaledThumbnail(string extension)
        => AssertStaticImagePipelineAsync(extension);

    [WebpWicFact]
    public Task StaticWebpImage_ProducesFullResolutionClipboardAndScaledThumbnail()
        => AssertStaticImagePipelineAsync("webp");

    private async Task AssertStaticImagePipelineAsync(string extension)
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

    [Fact]
    public async Task HeicFallbackDecoder_SelectsPrimaryItemColr_IgnoringUnrelatedLeadingColr()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        byte[] unrelatedIcc = CreateSrgbTestIccProfile();
        byte[] primaryAppleIcc = CreateAppleRgbIccProfile();
        byte[] multiColrHeic = CreateCoralHeicWithTwoColrBoxes(unrelatedIcc, primaryAppleIcc);

        using (var ms = new MemoryStream(multiColrHeic))
        {
            byte[]? extracted = HeicFallbackDecoder.TryExtractIccProfile(ms);
            Assert.Equal(primaryAppleIcc, extracted);
            Assert.NotEqual(unrelatedIcc, extracted);
        }

        string plainPath = Path.Combine(_sandbox.FullName, "plain-multi.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), plainPath);
        string multiPath = Path.Combine(_sandbox.FullName, "multi-colr.heic");
        File.WriteAllBytes(multiPath, multiColrHeic);

        byte[] plainPng = await fallbackService.RenderClipboardPngBytesAsync(plainPath);
        byte[] multiPng = await fallbackService.RenderClipboardPngBytesAsync(multiPath);

        var (pr, pg, pb) = SamplePixelRgb(plainPng, 64, 32);
        var (mr, mg, mb) = SamplePixelRgb(multiPng, 64, 32);
        Assert.True(mg > pg + 10 && mb > pb + 10,
            $"Expected primary AppleRGB ICC (2nd colr) to brighten Coral mid-tones: plain=({pr},{pg},{pb}), multi=({mr},{mg},{mb})");
    }

    [Fact]
    public void HeicFallbackDecoder_SupportsPitmVersion1_AndIpma15BitPropertyIndices()
    {
        byte[] unrelatedIcc = CreateSrgbTestIccProfile();
        byte[] primaryAppleIcc = CreateAppleRgbIccProfile();
        byte[] container = CreateMinimalHeicMetaWithPitmV1AndIpma15Bit(
            primaryItemId: 0x0001_0002u,
            otherItemId: 0x0001_0001u,
            otherIcc: unrelatedIcc,
            primaryIcc: primaryAppleIcc);

        using var ms = new MemoryStream(container);
        byte[]? extracted = HeicFallbackDecoder.TryExtractIccProfile(ms);
        Assert.Equal(primaryAppleIcc, extracted);
    }

    [Fact]
    public void HeicFallbackDecoder_FallsBackToFirstColr_WhenPitmAndIpmaAreAbsent()
    {
        byte[] appleIcc = CreateAppleRgbIccProfile();
        byte[] colrBox = BuildColrIccBox("rICC", appleIcc);
        byte[] ipcoBox = BuildBox("ipco", colrBox);
        byte[] iprpBox = BuildBox("iprp", ipcoBox);
        byte[] metaBox = BuildFullBox("meta", version: 0, flags: 0, iprpBox);

        using var ms = new MemoryStream(metaBox);
        byte[]? extracted = HeicFallbackDecoder.TryExtractIccProfile(ms);
        Assert.Equal(appleIcc, extracted);
    }

    [Fact]
    public void HeicFallbackDecoder_DoesNotUseOtherItemColr_WhenPrimaryHasNoColrAssociation()
    {
        byte[] unrelatedIcc = CreateAppleRgbIccProfile();
        byte[] pitmBox = BuildFullBox("pitm", version: 0, flags: 0, [0x00, 0x01]);
        byte[] colr1 = BuildColrIccBox("prof", unrelatedIcc);
        byte[] ipcoBox = BuildBox("ipco", colr1);
        // Item 2 owns colr1; primary item 1 has no colr association.
        byte[] ipmaBox = BuildFullBox("ipma", version: 0, flags: 0,
        [
            0x00, 0x00, 0x00, 0x01,
            0x00, 0x02, 0x01, 0x01
        ]);
        byte[] iprpBox = BuildBox("iprp", [.. ipcoBox, .. ipmaBox]);
        byte[] metaBox = BuildFullBox("meta", version: 0, flags: 0, [.. pitmBox, .. iprpBox]);

        using var ms = new MemoryStream(metaBox);
        var colorInfo = HeicFallbackDecoder.TryExtractColorInfo(ms);
        Assert.Null(colorInfo.IccProfile);
        Assert.Null(colorInfo.NclxColourPrimaries);
        Assert.False(colorInfo.IsDisplayP3);
    }

    [Fact]
    public async Task HeicFallbackDecoder_ConvertsNclxDisplayP3_ToSrgb()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        byte[] p3Heic = CreateCoralHeicWithNclxPrimaries(HeicFallbackDecoder.ColourPrimariesDisplayP3);

        using (var ms = new MemoryStream(p3Heic))
        {
            var colorInfo = HeicFallbackDecoder.TryExtractColorInfo(ms);
            Assert.Null(colorInfo.IccProfile);
            Assert.Equal(HeicFallbackDecoder.ColourPrimariesDisplayP3, colorInfo.NclxColourPrimaries);
            Assert.True(colorInfo.IsDisplayP3);
        }

        string plainPath = Path.Combine(_sandbox.FullName, "plain-nclx.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), plainPath);
        string p3Path = Path.Combine(_sandbox.FullName, "p3-nclx.heic");
        File.WriteAllBytes(p3Path, p3Heic);

        byte[] plainPng = await fallbackService.RenderClipboardPngBytesAsync(plainPath);
        byte[] p3Png = await fallbackService.RenderClipboardPngBytesAsync(p3Path);
        var (pr, pg, pb) = SamplePixelRgb(plainPng, 64, 32);
        var (dr, dg, db) = SamplePixelRgb(p3Png, 64, 32);

        // Display P3 Coral (~255,127,80) mapped to sRGB becomes deeper/more saturated (~255,117,64).
        Assert.True(dr >= 245 && dg <= pg - 5 && db <= pb - 10,
            $"Expected Display P3 nclx -> sRGB to saturate Coral: plain=({pr},{pg},{pb}), p3=({dr},{dg},{db})");

        var thumb = await fallbackService.GetOrCreateThumbnailAsync(p3Path, 64);
        byte[] thumbBytes = File.ReadAllBytes(thumb.ThumbnailPath);
        var (tr, tg, tb) = SamplePixelRgb(thumbBytes, 32, 16);
        Assert.True(tr >= 235 && tg <= pg - 4 && tb <= pb - 8,
            $"Expected Display P3 thumbnail to convert to sRGB: plain=({pr},{pg},{pb}), thumb=({tr},{tg},{tb})");

        // Verify exact Display P3 -> sRGB math for neutral gray (invariant) and saturated P3 red.
        byte[] bgra = [128, 128, 128, 255, 50, 50, 200, 255];
        HeicFallbackDecoder.ApplyDisplayP3ToSrgbBgra32(bgra, 2, CancellationToken.None);
        Assert.Equal((128, 128, 128, 255), (bgra[2], bgra[1], bgra[0], bgra[3]));
        Assert.InRange(Math.Abs(bgra[6] - 218), 0, 1); // R
        Assert.InRange(Math.Abs(bgra[5] - 24), 0, 1);  // G
        Assert.InRange(Math.Abs(bgra[4] - 40), 0, 1);  // B
    }

    [Fact]
    public async Task HeicFallbackDecoder_LimitsConcurrentFallbackDecodesToTwo_AndHonorsCancellation()
    {
        Assert.Equal(2, HeicFallbackDecoder.MaxConcurrentFallbackDecodes);
        byte[] coralBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));

        await HeicFallbackDecoder.FallbackDecodeSlots.WaitAsync();
        await HeicFallbackDecoder.FallbackDecodeSlots.WaitAsync();
        int heldSlots = 2;
        try
        {
            using var blockedStream = new MemoryStream(coralBytes);
            var waitingDecode = HeicFallbackDecoder.DecodeAsync(
                blockedStream, 64, PixelFormats.Bgr24, CancellationToken.None);

            // While both fallback slots are occupied, a 3rd decode must wait instead of running concurrently.
            await Task.Delay(50);
            Assert.False(waitingDecode.IsCompleted);

            // A waiting decode must honor cancellation promptly.
            using var cancelledStream = new MemoryStream(coralBytes);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                HeicFallbackDecoder.DecodeAsync(cancelledStream, 64, PixelFormats.Bgr24, cts.Token));

            // Releasing one slot allows the waiting decode to complete and return its slot cleanly.
            HeicFallbackDecoder.FallbackDecodeSlots.Release();
            heldSlots--;
            var (bitmap, w, h) = await waitingDecode;
            Assert.Equal((128, 64), (w, h));
            Assert.Equal((64, 32), (bitmap.PixelWidth, bitmap.PixelHeight));
        }
        finally
        {
            if (heldSlots > 0)
                HeicFallbackDecoder.FallbackDecodeSlots.Release(heldSlots);
        }

        Assert.Equal(2, HeicFallbackDecoder.FallbackDecodeSlots.CurrentCount);
    }

    [Fact]
    public async Task GetOrCreateThumbnailAndWarmup_FallbackHeic_PopulatesCompatibleCacheInSingleDecode()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string heicPath = Path.Combine(_sandbox.FullName, "warmup-photo.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), heicPath);

        var thumb = await fallbackService.GetOrCreateThumbnailAndWarmupAsync(heicPath, 64, 92);
        Assert.True(thumb.UsedFallbackDecoder);
        Assert.Equal((128, 64), (thumb.OriginalWidth, thumb.OriginalHeight));
        Assert.True(File.Exists(thumb.ThumbnailPath));

        var (thumbFmt, thumbW, thumbH, thumbSrgb) = InspectEncodedImage(File.ReadAllBytes(thumb.ThumbnailPath));
        Assert.Equal("jpeg", thumbFmt);
        Assert.Equal((64, 32), (thumbW, thumbH));
        Assert.True(thumbSrgb);

        string[] convertedFiles = Directory.GetFiles(Path.Combine(Cache, "converted"), "*.jpg", SearchOption.AllDirectories);
        Assert.Single(convertedFiles);
        Assert.Equal("warmup-photo.jpg", Path.GetFileName(convertedFiles[0]));

        // Lock the original HEIC exclusively: EnsureCompatibleFileAsync must hit the warmed-up disk cache
        // without opening or decoding the source HEIC file again.
        using var lockedSource = File.Open(heicPath, FileMode.Open, FileAccess.Read, FileShare.None);
        string compatiblePath = await fallbackService.EnsureCompatibleFileAsync(heicPath, 92);
        Assert.Equal(convertedFiles[0], compatiblePath);

        var (compFmt, compW, compH, compSrgb) = InspectEncodedImage(File.ReadAllBytes(compatiblePath));
        Assert.Equal("jpeg", compFmt);
        Assert.Equal((128, 64), (compW, compH));
        Assert.True(compSrgb);
    }

    [Fact]
    public async Task GetOrCreateThumbnailAndWarmup_NonHeic_DelegatesToThumbnailWithoutConvertedFile()
    {
        string jpegPath = CreateJpeg("non-heic-warmup.jpg", 320, 240);
        var thumb = await _service.GetOrCreateThumbnailAndWarmupAsync(jpegPath, 160, 92);

        Assert.Equal((320, 240), (thumb.OriginalWidth, thumb.OriginalHeight));
        Assert.True(File.Exists(thumb.ThumbnailPath));
        Assert.Empty(Directory.GetFiles(Path.Combine(Cache, "converted"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task GetOrCreateThumbnailAndWarmup_WarmupWriteFailure_DoesNotBlockThumbnailReturn()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string heicPath = Path.Combine(_sandbox.FullName, "warmup-locked-target.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), heicPath);

        // First compute the exact compatible path by converting once, then replace it with a locked 0-byte file
        // so CacheFiles.TryTouch misses and warmup's atomic replace fails with IOException.
        string expectedCompatible = await fallbackService.EnsureCompatibleFileAsync(heicPath, 92);
        File.WriteAllBytes(expectedCompatible, []);

        using var lockTarget = File.Open(expectedCompatible, FileMode.Open, FileAccess.Read, FileShare.None);
        var thumb = await fallbackService.GetOrCreateThumbnailAndWarmupAsync(heicPath, 64, 92);

        Assert.True(thumb.UsedFallbackDecoder);
        Assert.Equal((128, 64), (thumb.OriginalWidth, thumb.OriginalHeight));
        var (fmt, w, h, hasSrgb) = InspectEncodedImage(File.ReadAllBytes(thumb.ThumbnailPath));
        Assert.Equal("jpeg", fmt);
        Assert.Equal((64, 32), (w, h));
        Assert.True(hasSrgb);
    }

    [Fact]
    public async Task SharedRequest_CancellingAllWaiters_DoesNotDisposeCtsEarlyOrRaceWithNextRequest()
    {
        string key = $"shared-request-race-{Guid.NewGuid():N}";
        int runCount = 0;
        int activeWorkers = 0;
        int maxConcurrentWorkers = 0;
        int objectDisposedErrors = 0;

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Func<CancellationToken, Task<string>> work = async token =>
        {
            int current = Interlocked.Increment(ref activeWorkers);
            int prevMax;
            do
            {
                prevMax = Volatile.Read(ref maxConcurrentWorkers);
            } while (current > prevMax && Interlocked.CompareExchange(ref maxConcurrentWorkers, current, prevMax) != prevMax);

            int invocation = Interlocked.Increment(ref runCount);
            try
            {
                if (invocation == 1)
                {
                    try
                    {
                        using var reg = token.Register(() => { });
                        firstStarted.TrySetResult();
                        await allowFirstCleanup.Task.ConfigureAwait(false);
                        // Access token again AFTER waiters cancelled to verify CTS was NOT prematurely disposed.
                        bool cancelled = token.IsCancellationRequested;
                        if (cancelled)
                            token.ThrowIfCancellationRequested();
                    }
                    catch (ObjectDisposedException)
                    {
                        Interlocked.Increment(ref objectDisposedErrors);
                        throw;
                    }
                }

                await Task.Delay(20, token).ConfigureAwait(false);
                return $"ok-{invocation}";
            }
            finally
            {
                Interlocked.Decrement(ref activeWorkers);
            }
        };

        using var waiter1Cts = new CancellationTokenSource();
        using var waiter2Cts = new CancellationTokenSource();
        var waiter1 = SharedRequest<string>.RunAsync(key, work, waiter1Cts.Token);
        var waiter2 = SharedRequest<string>.RunAsync(key, work, waiter2Cts.Token);

        await firstStarted.Task;

        // Cancel all waiters while the first background worker is still active.
        waiter1Cts.Cancel();
        waiter2Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter2);

        // Immediately issue a new request for the same key while the first worker is still winding down.
        var nextRequest = SharedRequest<string>.RunAsync(key, work, CancellationToken.None);
        await Task.Delay(30);
        Assert.Equal(1, Volatile.Read(ref runCount)); // Must serialize behind the retiring worker.

        allowFirstCleanup.TrySetResult();
        string result = await nextRequest;

        Assert.Equal("ok-2", result);
        Assert.Equal(0, Volatile.Read(ref objectDisposedErrors));
        Assert.Equal(1, Volatile.Read(ref maxConcurrentWorkers));
        Assert.Equal(2, Volatile.Read(ref runCount));
    }

    [Fact]
    public async Task CompatibleFile_TruncatesLongUnicodeAndEmojiStemTo80Chars_WithoutSplittingSurrogates()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);

        // 79 BMP chars + 1 emoji surrogate pair (indices 79 & 80) + trailing Chinese text (total > 120 UTF-16 chars).
        string longStem = new string('旅', 79) + "🌅" + new string('拍', 45);
        Assert.True(longStem.Length > 120);
        Assert.Equal(79, ImagePipelineService.TruncateStem(longStem, 80).Length);
        Assert.Equal(80, ImagePipelineService.TruncateStem(new string('A', 180), 80).Length);

        string heicPath = Path.Combine(_sandbox.FullName, longStem + ".heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), heicPath);

        string compatiblePath = await fallbackService.EnsureCompatibleFileAsync(heicPath, 92);
        Assert.True(File.Exists(compatiblePath));

        string hashDir = Path.GetDirectoryName(compatiblePath)!;
        Assert.Equal(Path.Combine(Cache, "converted"), Path.GetDirectoryName(hashDir));
        Assert.Equal(32, Path.GetFileName(hashDir).Length);
        Assert.True(Path.GetFileName(hashDir).All(Uri.IsHexDigit));

        string truncatedStem = Path.GetFileNameWithoutExtension(compatiblePath);
        Assert.Equal(79, truncatedStem.Length);
        Assert.Equal(new string('旅', 79), truncatedStem);
        Assert.DoesNotContain(truncatedStem, char.IsSurrogate);
        Assert.Equal(new string('旅', 79) + ".jpg", Path.GetFileName(compatiblePath));
        Assert.True(Path.GetFileName(compatiblePath).Length <= 80 + 4);

        var (fmt, w, h, hasSrgb) = InspectEncodedImage(File.ReadAllBytes(compatiblePath));
        Assert.Equal("jpeg", fmt);
        Assert.Equal((128, 64), (w, h));
        Assert.True(hasSrgb);
    }

    [Fact]
    public async Task CompatibleFile_UsesCleanFileNameInHashSubdirectory_WithoutNameCollisions()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string dirA = Directory.CreateDirectory(Path.Combine(_sandbox.FullName, "folderA")).FullName;
        string dirB = Directory.CreateDirectory(Path.Combine(_sandbox.FullName, "folderB")).FullName;
        string heicA = Path.Combine(dirA, "IMG_1024.HEIC");
        string heicB = Path.Combine(dirB, "IMG_1024.HEIC");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), heicA);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), heicB);

        string jpgA = await fallbackService.EnsureCompatibleFileAsync(heicA, 92);
        string jpgB = await fallbackService.EnsureCompatibleFileAsync(heicB, 92);

        Assert.NotEqual(jpgA, jpgB);
        Assert.Equal("IMG_1024.jpg", Path.GetFileName(jpgA));
        Assert.Equal("IMG_1024.jpg", Path.GetFileName(jpgB));
        Assert.NotEqual(Path.GetDirectoryName(jpgA), Path.GetDirectoryName(jpgB));
        Assert.Equal(Path.Combine(Cache, "converted"), Path.GetDirectoryName(Path.GetDirectoryName(jpgA)!));
        Assert.Equal(Path.Combine(Cache, "converted"), Path.GetDirectoryName(Path.GetDirectoryName(jpgB)!));

        Assert.Equal("image", ImagePipelineService.SanitizeCompatibleStem(""));
        Assert.Equal("image", ImagePipelineService.SanitizeCompatibleStem("   ...   "));
        Assert.Equal("_CON", ImagePipelineService.SanitizeCompatibleStem("CON"));
        Assert.Equal("a_b_c", ImagePipelineService.SanitizeCompatibleStem("a:b*c"));
    }

    [Fact]
    public async Task Purge_RecursivelyEvictsConvertedSubdirectoriesAndShellIcons_PrunesEmptyDirs_AndSkipsReparsePoints()
    {
        string expiredHashDir = Path.Combine(Cache, "converted", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        string lruHashDir = Path.Combine(Cache, "converted", "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");
        string keepHashDir = Path.Combine(Cache, "converted", "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC");
        string foreignFileDir = Path.Combine(Cache, "converted", "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD");

        string expiredConverted = CreateEntry(Path.Combine("converted", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"), "IMG_0001.jpg");
        string orphanTmp = CreateEntry(Path.Combine("converted", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"), "stale.tmp");
        string lruConverted = CreateEntry(Path.Combine("converted", "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"), "IMG_0002.jpg");
        string freshConverted = CreateEntry(Path.Combine("converted", "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC"), "IMG_0003.jpg");
        string foreignNote = CreateEntry(Path.Combine("converted", "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD"), "user.txt");
        string expiredIcon = CreateEntry("shell-icons", "old-icon.png");
        string freshIcon = CreateEntry("shell-icons", "fresh-icon.png");
        string orphanIconTmp = CreateEntry("shell-icons", "icon.tmp");

        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(expiredConverted, now.AddDays(-2));
        File.SetLastWriteTimeUtc(expiredIcon, now.AddDays(-2));
        File.SetLastAccessTimeUtc(lruConverted, now.AddHours(-3));
        File.SetLastAccessTimeUtc(freshConverted, now.AddHours(-1));
        File.SetLastAccessTimeUtc(freshIcon, now.AddMinutes(-30));

        // Create a real NTFS directory junction inside converted\ pointing outside the cache.
        string outsideTargetDir = Directory.CreateDirectory(Path.Combine(_sandbox.FullName, "outside-target")).FullName;
        string outsideExpiredJpg = Path.Combine(outsideTargetDir, "do-not-delete.jpg");
        File.WriteAllBytes(outsideExpiredJpg, new byte[10]);
        File.SetLastWriteTimeUtc(outsideExpiredJpg, now.AddDays(-5));

        string junctionPath = Path.Combine(Cache, "converted", "EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE");
        CreateDirectoryJunction(junctionPath, outsideTargetDir);
        try
        {
            Assert.True(new DirectoryInfo(junctionPath).Attributes.HasFlag(FileAttributes.ReparsePoint));

            // CacheFiles.WriteBytes must also refuse to traverse a reparse-point parent directory.
            string writeThroughJunction = Path.Combine(junctionPath, "escape.jpg");
            Assert.Throws<IOException>(() => CacheFiles.WriteBytes([1, 2, 3], writeThroughJunction, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(outsideTargetDir, "escape.jpg")));

            // Budget of 20 bytes retains freshConverted (10B) + freshIcon (10B) and LRU-evicts lruConverted (10B).
            await _service.PurgeExpiredCacheAsync(20, TimeSpan.FromDays(1));

            Assert.False(File.Exists(expiredConverted));
            Assert.False(File.Exists(orphanTmp));
            Assert.False(File.Exists(lruConverted));
            Assert.False(File.Exists(expiredIcon));
            Assert.False(File.Exists(orphanIconTmp));

            // Emptied converted\{hash} subdirectories are pruned automatically.
            Assert.False(Directory.Exists(expiredHashDir));
            Assert.False(Directory.Exists(lruHashDir));

            // Retained files, foreign files, and the external junction target remain completely untouched.
            Assert.True(File.Exists(freshConverted));
            Assert.True(Directory.Exists(keepHashDir));
            Assert.True(File.Exists(foreignNote));
            Assert.True(Directory.Exists(foreignFileDir));
            Assert.True(File.Exists(freshIcon));
            Assert.True(Directory.Exists(junctionPath));
            Assert.True(File.Exists(outsideExpiredJpg));
        }
        finally
        {
            // Detach the NTFS junction before sandbox recursive cleanup.
            if (Directory.Exists(junctionPath))
                Directory.Delete(junctionPath, recursive: false);
        }
    }

    [Fact]
    public async Task GetOrCreateThumbnailAndWarmup_WithEmbeddedThumbnail_UsesFastPathWithoutFullDecode()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);

        // Case 1: Valid 256x128 grid primary + 128x64 embedded 'thmb' thumbnail.
        // Thumbnail warmup must take the fast 'thmb' path and leave converted\ empty for UI's background queue.
        string validPath = Path.Combine(_sandbox.FullName, "iphone-with-thmb.heic");
        File.WriteAllBytes(validPath, CreateHeicWithEmbeddedThumbnail(corruptPrimaryPixels: false));

        var thumb = await fallbackService.GetOrCreateThumbnailAndWarmupAsync(validPath, maxPixelSize: 64, compatibleJpegQuality: 92);
        Assert.True(thumb.UsedFallbackDecoder);
        Assert.Equal((256, 128), (thumb.OriginalWidth, thumb.OriginalHeight));
        var (thumbFmt, thumbW, thumbH, thumbSrgb) = InspectEncodedImage(File.ReadAllBytes(thumb.ThumbnailPath));
        Assert.Equal("jpeg", thumbFmt);
        Assert.Equal((64, 32), (thumbW, thumbH));
        Assert.True(thumbSrgb);
        Assert.Empty(Directory.GetFiles(Path.Combine(Cache, "converted"), "*", SearchOption.AllDirectories));

        // Later explicit EnsureCompatibleFileAsync decodes the 256x128 primary into converted\{hash}\{name}.jpg.
        string compatiblePath = await fallbackService.EnsureCompatibleFileAsync(validPath, 92);
        Assert.Equal("iphone-with-thmb.jpg", Path.GetFileName(compatiblePath));
        var (compFmt, compW, compH, compSrgb) = InspectEncodedImage(File.ReadAllBytes(compatiblePath));
        Assert.Equal("jpeg", compFmt);
        Assert.Equal((256, 128), (compW, compH));
        Assert.True(compSrgb);

        // Case 2: Primary frame payload is intentionally corrupted while embedded 'thmb' is valid.
        // Fast path succeeds without ever touching the primary H.265 stream; full compatible decode fails.
        string corruptPrimaryPath = Path.Combine(_sandbox.FullName, "corrupt-primary-valid-thmb.heic");
        File.WriteAllBytes(corruptPrimaryPath, CreateHeicWithEmbeddedThumbnail(corruptPrimaryPixels: true));

        var fastThumb = await fallbackService.GetOrCreateThumbnailAndWarmupAsync(corruptPrimaryPath, maxPixelSize: 64, compatibleJpegQuality: 92);
        Assert.True(fastThumb.UsedFallbackDecoder);
        Assert.Equal((256, 128), (fastThumb.OriginalWidth, fastThumb.OriginalHeight));
        var (_, fastW, fastH, _) = InspectEncodedImage(File.ReadAllBytes(fastThumb.ThumbnailPath));
        Assert.Equal((64, 32), (fastW, fastH));
        Assert.Empty(Directory.GetFiles(Path.Combine(Cache, "converted"), "corrupt-primary-valid-thmb.jpg", SearchOption.AllDirectories));

        await Assert.ThrowsAsync<InvalidDataException>(() => fallbackService.EnsureCompatibleFileAsync(corruptPrimaryPath, 92));
    }

    [Fact]
    public async Task GetOrCreateThumbnailAndWarmup_WhenFullResWarmupSlotsBusy_ReturnsThumbnailWithoutStallingOrLeaking()
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        string heicPath = Path.Combine(_sandbox.FullName, "slot-busy.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), heicPath);

        int acquired = 0;
        while (ImagePipelineService.FullResWarmupSlots.Wait(0))
            acquired++;
        Assert.Equal(ImagePipelineService.MaxConcurrentFullResWarmups, acquired);

        try
        {
            // Even when all full-res warmup slots are occupied, thumbnail generation must not block or deadlock;
            // it returns the scaled thumbnail immediately without retaining an extra full-res bitmap.
            var thumb = await fallbackService.GetOrCreateThumbnailAndWarmupAsync(heicPath, 64, 92);
            Assert.True(thumb.UsedFallbackDecoder);
            Assert.Equal((128, 64), (thumb.OriginalWidth, thumb.OriginalHeight));
            Assert.True(File.Exists(thumb.ThumbnailPath));
            Assert.Empty(Directory.GetFiles(Path.Combine(Cache, "converted"), "*", SearchOption.AllDirectories));
        }
        finally
        {
            ImagePipelineService.FullResWarmupSlots.Release(acquired);
        }

        Assert.Equal(ImagePipelineService.MaxConcurrentFullResWarmups, ImagePipelineService.FullResWarmupSlots.CurrentCount);
    }

    [Theory]
    [InlineData((byte)0, 1u, 10u, 11u)]
    [InlineData((byte)1, 0x0001_0001u, 0x0001_0010u, 0x0001_0011u)]
    public void HeicFallbackDecoder_GridPrimaryWithoutDirectColr_InheritsTileDisplayP3ViaIrefDimg(
        byte irefVersion,
        uint primaryGridId,
        uint firstTileWithoutColr,
        uint secondTileWithP3)
    {
        byte[] pitmBox = BuildPitmBox(irefVersion, primaryGridId);
        byte[] irefBox = BuildIrefDimgBox(irefVersion, primaryGridId, [firstTileWithoutColr, secondTileWithP3]);
        byte[] p3Nclx = BuildColrNclxBox(
            HeicFallbackDecoder.ColourPrimariesDisplayP3,
            HeicFallbackDecoder.TransferSrgb,
            matrixCoefficients: 6,
            fullRange: true);
        byte[] ipcoBox = BuildBox("ipco", p3Nclx);
        // Primary grid has no direct colr; first tile has no colr; second tile owns property 1 (Display P3 nclx).
        byte[] ipmaBox = BuildIpmaBox(irefVersion, [(secondTileWithP3, [1])]);
        byte[] iprpBox = BuildBox("iprp", [.. ipcoBox, .. ipmaBox]);
        byte[] metaBox = BuildFullBox("meta", version: 0, flags: 0, [.. pitmBox, .. irefBox, .. iprpBox]);

        using var ms = new MemoryStream(metaBox);
        var colorInfo = HeicFallbackDecoder.TryExtractColorInfo(ms);
        Assert.Null(colorInfo.IccProfile);
        Assert.Equal(HeicFallbackDecoder.ColourPrimariesDisplayP3, colorInfo.NclxColourPrimaries);
        Assert.Equal(HeicFallbackDecoder.TransferSrgb, colorInfo.NclxTransferCharacteristics);
        Assert.Equal((ushort)6, colorInfo.NclxMatrixCoefficients);
        Assert.True(colorInfo.NclxFullRange);
        Assert.True(colorInfo.IsDisplayP3);
    }

    [Fact]
    public void HeicFallbackDecoder_PrimaryDirectColr_TakesPrecedenceOverIrefDimgTileColr()
    {
        byte[] primaryIcc = CreateAppleRgbIccProfile();
        byte[] pitmBox = BuildPitmBox(version: 0, itemId: 1);
        byte[] irefBox = BuildIrefDimgBox(version: 0, fromItemId: 1, toItemIds: [2]);

        byte[] p3Nclx = BuildColrNclxBox(HeicFallbackDecoder.ColourPrimariesDisplayP3, HeicFallbackDecoder.TransferSrgb, 6, true);
        byte[] appleColr = BuildColrIccBox("prof", primaryIcc);
        byte[] ipcoBox = BuildBox("ipco", [.. p3Nclx, .. appleColr]);

        // Tile 2 owns prop 1 (Display P3 nclx); primary item 1 directly owns prop 2 (AppleRGB ICC).
        byte[] ipmaBox = BuildIpmaBox(version: 0, [(2u, [1]), (1u, [2])]);
        byte[] iprpBox = BuildBox("iprp", [.. ipcoBox, .. ipmaBox]);
        byte[] metaBox = BuildFullBox("meta", version: 0, flags: 0, [.. pitmBox, .. irefBox, .. iprpBox]);

        using var ms = new MemoryStream(metaBox);
        var colorInfo = HeicFallbackDecoder.TryExtractColorInfo(ms);
        Assert.Equal(primaryIcc, colorInfo.IccProfile);
        Assert.False(colorInfo.IsDisplayP3);
    }

    [Theory]
    [InlineData(HeicFallbackDecoder.TransferBt709, true)]
    [InlineData(HeicFallbackDecoder.TransferSmpte170M, true)]
    [InlineData(HeicFallbackDecoder.TransferSrgb, true)]
    [InlineData(HeicFallbackDecoder.TransferBt2020_10Bit, true)]
    [InlineData(HeicFallbackDecoder.TransferBt2020_12Bit, true)]
    [InlineData(HeicFallbackDecoder.TransferPq, false)]
    [InlineData(HeicFallbackDecoder.TransferHlg, false)]
    [InlineData((ushort)2, false)]
    public async Task HeicFallbackDecoder_NclxTransferValidation_OnlyAppliesSdrMatrixToSdrDisplayP3(
        ushort transferCharacteristics,
        bool expectSdrP3Conversion)
    {
        var fallbackService = new ImagePipelineService(Cache, forceHeicFallbackDecoder: true);
        byte[] heicBytes = CreateCoralHeicWithNclx(
            HeicFallbackDecoder.ColourPrimariesDisplayP3,
            transferCharacteristics);

        using (var ms = new MemoryStream(heicBytes))
        {
            var info = HeicFallbackDecoder.TryExtractColorInfo(ms);
            Assert.Equal(HeicFallbackDecoder.ColourPrimariesDisplayP3, info.NclxColourPrimaries);
            Assert.Equal(transferCharacteristics, info.NclxTransferCharacteristics);
            Assert.Equal(expectSdrP3Conversion, info.IsDisplayP3);
        }

        string plainPath = Path.Combine(_sandbox.FullName, $"plain-tc-{transferCharacteristics}.heic");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "coral.heic"), plainPath);
        string testPath = Path.Combine(_sandbox.FullName, $"p3-tc-{transferCharacteristics}.heic");
        File.WriteAllBytes(testPath, heicBytes);

        byte[] plainPng = await fallbackService.RenderClipboardPngBytesAsync(plainPath);
        byte[] testPng = await fallbackService.RenderClipboardPngBytesAsync(testPath);
        var (pr, pg, pb) = SamplePixelRgb(plainPng, 64, 32);
        var (tr, tg, tb) = SamplePixelRgb(testPng, 64, 32);

        if (expectSdrP3Conversion)
        {
            Assert.True(tr >= 245 && tg <= pg - 5 && tb <= pb - 10,
                $"Expected SDR transfer={transferCharacteristics} to convert Display P3->sRGB: plain=({pr},{pg},{pb}), actual=({tr},{tg},{tb})");
        }
        else
        {
            Assert.Equal((pr, pg, pb), (tr, tg, tb));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(6)]
    public void HeicFallbackDecoder_TruncatedNclxAndMalformedIref_SkipSafelyWithoutThrowing(int nclxPayloadLength)
    {
        byte[] fullNclxPayload = [0x00, 0x0C, 0x00, 0x0D, 0x00, 0x06, 0x80];
        byte[] colrPayload = new byte[4 + nclxPayloadLength];
        "nclx"u8.CopyTo(colrPayload);
        fullNclxPayload.AsSpan(0, nclxPayloadLength).CopyTo(colrPayload.AsSpan(4));

        byte[] pitmBox = BuildPitmBox(version: 0, itemId: 1);
        byte[] colrBox = BuildBox("colr", colrPayload);
        byte[] ipcoBox = BuildBox("ipco", colrBox);
        byte[] ipmaBox = BuildIpmaBox(version: 0, [(1u, [1])]);
        byte[] iprpBox = BuildBox("iprp", [.. ipcoBox, .. ipmaBox]);

        // Also include a malformed truncated iref box claiming 500 dimg targets with only 1 byte of payload.
        byte[] badDimg = BuildBox("dimg", [0x00, 0x01, 0x01, 0xF4, 0x00]);
        byte[] badIref = BuildFullBox("iref", version: 0, flags: 0, badDimg);

        byte[] metaBox = BuildFullBox("meta", version: 0, flags: 0, [.. pitmBox, .. badIref, .. iprpBox]);

        using var ms = new MemoryStream(metaBox);
        var info = HeicFallbackDecoder.TryExtractColorInfo(ms);
        Assert.False(info.HasColorInfo);
        Assert.False(info.IsDisplayP3);
        Assert.Null(info.NclxColourPrimaries);
        Assert.Null(info.NclxTransferCharacteristics);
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

    internal static byte[] CreateSolidWebP(int width, int height, byte r, byte g, byte b)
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

    private static byte[] CreateCoralHeicWithTwoColrBoxes(byte[] firstUnrelatedIcc, byte[] secondPrimaryIcc)
    {
        byte[] coral = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));
        int metaIdx = coral.AsSpan().IndexOf("meta"u8) - 4;
        int ilocIdx = coral.AsSpan().IndexOf("iloc"u8) - 4;
        int iprpIdx = coral.AsSpan().IndexOf("iprp"u8) - 4;
        int ipcoIdx = coral.AsSpan().IndexOf("ipco"u8) - 4;
        int colrIdx = coral.AsSpan().IndexOf("colr"u8) - 4;
        int ipmaIdx = coral.AsSpan().IndexOf("ipma"u8) - 4;
        int mdatIdx = coral.AsSpan().IndexOf("mdat"u8) - 4;
        int mdatData = mdatIdx + 8;

        int oldColrSize = (int)BinaryPrimitives.ReadUInt32BigEndian(coral.AsSpan(colrIdx, 4));
        int oldIpmaSize = (int)BinaryPrimitives.ReadUInt32BigEndian(coral.AsSpan(ipmaIdx, 4));

        byte[] colr1 = BuildColrIccBox("prof", firstUnrelatedIcc);
        byte[] colr2 = BuildColrIccBox("prof", secondPrimaryIcc);

        // Rebuild ipma: item 2 (non-primary) -> prop 2 (colr1); item 1 (primary) -> prop 1 (hvcC), 3 (colr2), 4 (ispe), 5 (pixi).
        byte[] ipmaPayload =
        [
            0x00, 0x00, 0x00, 0x02,       // entry_count = 2
            0x00, 0x02, 0x01, 0x02,       // item_ID = 2, count = 1, prop 2 (unrelated colr1)
            0x00, 0x01, 0x04, 0x81, 0x03, 0x04, 0x05 // item_ID = 1, count = 4, props 1(essential), 3(primary colr2), 4, 5
        ];
        byte[] newIpma = BuildFullBox("ipma", version: 0, flags: 0, ipmaPayload);

        int ipcoDelta = (colr1.Length + colr2.Length) - oldColrSize;
        int ipmaDelta = newIpma.Length - oldIpmaSize;
        int totalDelta = ipcoDelta + ipmaDelta;

        var list = new List<byte>(coral.Length + totalDelta);
        list.AddRange(coral.AsSpan(0, colrIdx));
        list.AddRange(colr1);
        list.AddRange(colr2);
        list.AddRange(coral.AsSpan(colrIdx + oldColrSize, ipmaIdx - (colrIdx + oldColrSize)));
        list.AddRange(newIpma);
        list.AddRange(coral.AsSpan(ipmaIdx + oldIpmaSize));

        AddBe32(list, metaIdx, totalDelta);
        AddBe32(list, iprpIdx, totalDelta);
        AddBe32(list, ipcoIdx, ipcoDelta);
        PatchIlocDataOffset(list, coral, ilocIdx, mdatData, totalDelta);
        return list.ToArray();
    }

    private static byte[] CreateCoralHeicWithNclxPrimaries(ushort colourPrimaries)
        => CreateCoralHeicWithNclx(colourPrimaries, HeicFallbackDecoder.TransferSrgb);

    private static byte[] CreateCoralHeicWithNclx(ushort colourPrimaries, ushort transferCharacteristics)
    {
        byte[] heic = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));
        int colrIdx = heic.AsSpan().IndexOf("colr"u8) - 4;
        Assert.True(colrIdx >= 0);
        Assert.Equal("nclx", Encoding.ASCII.GetString(heic, colrIdx + 8, 4));
        BinaryPrimitives.WriteUInt16BigEndian(heic.AsSpan(colrIdx + 12, 2), colourPrimaries);
        BinaryPrimitives.WriteUInt16BigEndian(heic.AsSpan(colrIdx + 14, 2), transferCharacteristics);
        return heic;
    }

    private static byte[] CreateHeicWithEmbeddedThumbnail(bool corruptPrimaryPixels)
    {
        byte[] coral = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "coral.heic"));

        // Reuse the exact ftyp, hdlr, hvcC, colr, pixi, and 128x64 HEVC mdat payload from coral.heic.
        byte[] ftypBox = coral[..0x1C];
        byte[] hdlrBox = coral[0x28..0x49];
        byte[] hvcCBox = coral[0xAC..0x124];
        byte[] colrBox = coral[0x124..0x137];
        byte[] pixiBox = coral[0x14B..0x15B];
        byte[] coralMdatPayload = coral[0x17A..]; // 35 bytes valid 128x64 HEVC frame

        // Primary item 1: 256x128 'grid' (2x2 tiles of item 2), or corrupted 'hvc1' when corruptPrimaryPixels is true.
        // Thumbnail item 2: 128x64 'hvc1' using valid coralMdatPayload, linked via iref 'thmb' (2 -> 1).
        byte[] primaryPayload = corruptPrimaryPixels
            ? [0x00, 0x00, 0x00, 0x04, 0xFF, 0xFF, 0xFF, 0xFF]
            : [0x00, 0x00, 0x01, 0x01, 0x01, 0x00, 0x00, 0x80]; // grid v0, 2 rows x 2 cols, 256x128

        byte[] infe1 = BuildFullBox("infe", version: 2, flags: 0,
        [
            0x00, 0x01, 0x00, 0x00,
            ..(corruptPrimaryPixels ? "hvc1"u8.ToArray() : "grid"u8.ToArray()),
            0x00
        ]);
        byte[] infe2 = BuildFullBox("infe", version: 2, flags: 0,
        [
            0x00, 0x02, 0x00, 0x00,
            (byte)'h', (byte)'v', (byte)'c', (byte)'1',
            0x00
        ]);
        byte[] iinfBox = BuildFullBox("iinf", version: 0, flags: 0, [0x00, 0x02, .. infe1, .. infe2]);
        byte[] pitmBox = BuildPitmBox(version: 0, itemId: 1);

        var irefChildren = new List<byte>();
        if (!corruptPrimaryPixels)
            irefChildren.AddRange(BuildBox("dimg", [0x00, 0x01, 0x00, 0x04, 0x00, 0x02, 0x00, 0x02, 0x00, 0x02, 0x00, 0x02]));
        irefChildren.AddRange(BuildBox("thmb", [0x00, 0x02, 0x00, 0x01, 0x00, 0x01]));
        byte[] irefBox = BuildFullBox("iref", version: 0, flags: 0, [.. irefChildren]);

        byte[] ispe256x128 = BuildFullBox("ispe", version: 0, flags: 0,
            [0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x80]);
        byte[] ispe128x64 = BuildFullBox("ispe", version: 0, flags: 0,
            [0x00, 0x00, 0x00, 0x80, 0x00, 0x00, 0x00, 0x40]);

        // ipco properties: 1=hvcC, 2=colr, 3=ispe(256x128), 4=ispe(128x64), 5=pixi
        byte[] ipcoBox = BuildBox("ipco", [.. hvcCBox, .. colrBox, .. ispe256x128, .. ispe128x64, .. pixiBox]);
        byte[] ipmaBox = corruptPrimaryPixels
            ? BuildIpmaBox(version: 0, [(1u, [1, 2, 3, 5]), (2u, [1, 2, 4, 5])], essentialIndices: [1])
            : BuildIpmaBox(version: 0, [(1u, [3, 5]), (2u, [1, 2, 4, 5])], essentialIndices: [1]);
        byte[] iprpBox = BuildBox("iprp", [.. ipcoBox, .. ipmaBox]);

        // Build iloc v1: item 1 ('grid') uses construction_method=1 (idat) when valid, or 0 (mdat) when corrupted;
        // item 2 ('hvc1' thumbnail/tile) uses construction_method=0 (mdat).
        static byte[] BuildIlocV1(
            ushort item1Method,
            uint item1Offset,
            uint item1Len,
            uint item2Offset,
            uint item2Len)
        {
            // 2 bytes sizes + 2 bytes item_count + 2 items * (2 id + 2 method + 2 dref + 4 base + 2 extCount + 4 extOff + 4 extLen)
            byte[] payload = new byte[4 + 20 * 2];
            payload[0] = 0x44; // offset_size=4, length_size=4
            payload[1] = 0x40; // base_offset_size=4, index_size=0
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), 2); // item_count = 2

            int p = 4;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 1); p += 2;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), item1Method); p += 2;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 0); p += 2; // data_ref_idx
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(p, 4), item1Offset); p += 4;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 1); p += 2; // extent_count
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(p, 4), 0); p += 4; // extent_offset
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(p, 4), item1Len); p += 4;

            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 2); p += 2;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 0); p += 2; // file_offset (mdat)
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 0); p += 2;
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(p, 4), item2Offset); p += 4;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(p, 2), 1); p += 2;
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(p, 4), 0); p += 4;
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(p, 4), item2Len);
            return BuildFullBox("iloc", version: 1, flags: 0, payload);
        }

        ushort item1Method = corruptPrimaryPixels ? (ushort)0 : (ushort)1;
        byte[] idatBox = corruptPrimaryPixels ? [] : BuildBox("idat", primaryPayload);
        byte[] mdatPayload = corruptPrimaryPixels ? [.. primaryPayload, .. coralMdatPayload] : coralMdatPayload;

        byte[] dummyIloc = BuildIlocV1(item1Method, 0, (uint)primaryPayload.Length, 0, (uint)coralMdatPayload.Length);
        byte[] dummyMeta = BuildFullBox("meta", version: 0, flags: 0,
            [.. hdlrBox, .. dummyIloc, .. iinfBox, .. pitmBox, .. irefBox, .. iprpBox, .. idatBox]);

        uint mdatDataStart = (uint)(ftypBox.Length + dummyMeta.Length + 8);
        uint item1Offset = corruptPrimaryPixels ? mdatDataStart : 0u;
        uint item2Offset = corruptPrimaryPixels ? mdatDataStart + (uint)primaryPayload.Length : mdatDataStart;

        byte[] ilocBox = BuildIlocV1(item1Method, item1Offset, (uint)primaryPayload.Length, item2Offset, (uint)coralMdatPayload.Length);
        byte[] metaBox = BuildFullBox("meta", version: 0, flags: 0,
            [.. hdlrBox, .. ilocBox, .. iinfBox, .. pitmBox, .. irefBox, .. iprpBox, .. idatBox]);
        byte[] mdatBox = BuildBox("mdat", mdatPayload);

        return [.. ftypBox, .. metaBox, .. mdatBox];
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetPath)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(process);
        process!.WaitForExit(5000);
        Assert.Equal(0, process.ExitCode);
    }

    private static byte[] BuildPitmBox(byte version, uint itemId)
    {
        if (version == 0)
        {
            byte[] payload = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)itemId);
            return BuildFullBox("pitm", version: 0, flags: 0, payload);
        }

        byte[] payload32 = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload32, itemId);
        return BuildFullBox("pitm", version: 1, flags: 0, payload32);
    }

    private static byte[] BuildIrefDimgBox(byte version, uint fromItemId, uint[] toItemIds)
    {
        int idBytes = version == 0 ? 2 : 4;
        byte[] dimgPayload = new byte[idBytes + 2 + toItemIds.Length * idBytes];
        int p = 0;
        if (version == 0)
            BinaryPrimitives.WriteUInt16BigEndian(dimgPayload.AsSpan(p, 2), (ushort)fromItemId);
        else
            BinaryPrimitives.WriteUInt32BigEndian(dimgPayload.AsSpan(p, 4), fromItemId);
        p += idBytes;

        BinaryPrimitives.WriteUInt16BigEndian(dimgPayload.AsSpan(p, 2), (ushort)toItemIds.Length);
        p += 2;

        foreach (uint toId in toItemIds)
        {
            if (version == 0)
                BinaryPrimitives.WriteUInt16BigEndian(dimgPayload.AsSpan(p, 2), (ushort)toId);
            else
                BinaryPrimitives.WriteUInt32BigEndian(dimgPayload.AsSpan(p, 4), toId);
            p += idBytes;
        }

        return BuildFullBox("iref", version, flags: 0, BuildBox("dimg", dimgPayload));
    }

    private static byte[] BuildColrNclxBox(ushort primaries, ushort transfer, ushort matrixCoefficients, bool fullRange)
    {
        byte[] payload = new byte[11];
        "nclx"u8.CopyTo(payload);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4, 2), primaries);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(6, 2), transfer);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(8, 2), matrixCoefficients);
        payload[10] = fullRange ? (byte)0x80 : (byte)0x00;
        return BuildBox("colr", payload);
    }

    private static byte[] BuildIpmaBox(byte version, (uint ItemId, int[] PropIndices)[] entries, int[]? essentialIndices = null)
    {
        var essential = essentialIndices is null ? null : new HashSet<int>(essentialIndices);
        var buf = new List<byte>();
        Span<byte> tmp4 = stackalloc byte[4];
        Span<byte> tmp2 = stackalloc byte[2];

        BinaryPrimitives.WriteUInt32BigEndian(tmp4, (uint)entries.Length);
        buf.AddRange(tmp4);

        foreach (var (itemId, props) in entries)
        {
            if (version == 0)
            {
                BinaryPrimitives.WriteUInt16BigEndian(tmp2, (ushort)itemId);
                buf.AddRange(tmp2);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(tmp4, itemId);
                buf.AddRange(tmp4);
            }

            buf.Add((byte)props.Length);
            foreach (int propIndex in props)
            {
                byte encoded = (byte)(propIndex & 0x7F);
                if (essential?.Contains(propIndex) == true)
                    encoded |= 0x80;
                buf.Add(encoded);
            }
        }

        return BuildFullBox("ipma", version, flags: 0, [.. buf]);
    }

    private static byte[] CreateMinimalHeicMetaWithPitmV1AndIpma15Bit(
        uint primaryItemId,
        uint otherItemId,
        byte[] otherIcc,
        byte[] primaryIcc)
    {
        byte[] pitmPayload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(pitmPayload, primaryItemId);
        byte[] pitmBox = BuildFullBox("pitm", version: 1, flags: 0, pitmPayload);

        byte[] colr1 = BuildColrIccBox("prof", otherIcc);
        byte[] colr2 = BuildColrIccBox("rICC", primaryIcc);
        byte[] ipcoBox = BuildBox("ipco", [.. colr1, .. colr2]);

        // ipma version 1 (32-bit item_ID) + flags = 1 (15-bit property_index).
        byte[] ipmaPayload = new byte[4 + (4 + 1 + 2) + (4 + 1 + 2)];
        BinaryPrimitives.WriteUInt32BigEndian(ipmaPayload.AsSpan(0, 4), 2); // entry_count = 2
        BinaryPrimitives.WriteUInt32BigEndian(ipmaPayload.AsSpan(4, 4), otherItemId);
        ipmaPayload[8] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(ipmaPayload.AsSpan(9, 2), 0x8001); // essential + index 1
        BinaryPrimitives.WriteUInt32BigEndian(ipmaPayload.AsSpan(11, 4), primaryItemId);
        ipmaPayload[15] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(ipmaPayload.AsSpan(16, 2), 0x0002); // non-essential + index 2
        byte[] ipmaBox = BuildFullBox("ipma", version: 1, flags: 1, ipmaPayload);

        byte[] iprpBox = BuildBox("iprp", [.. ipcoBox, .. ipmaBox]);
        return BuildFullBox("meta", version: 0, flags: 0, [.. pitmBox, .. iprpBox]);
    }

    private static byte[] BuildColrIccBox(string colourType, byte[] iccBytes)
    {
        byte[] payload = new byte[4 + iccBytes.Length];
        Encoding.ASCII.GetBytes(colourType).CopyTo(payload, 0);
        iccBytes.CopyTo(payload.AsSpan(4));
        return BuildBox("colr", payload);
    }

    private static byte[] BuildBox(string fourCc, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes(fourCc).CopyTo(box, 4);
        payload.CopyTo(box.AsSpan(8));
        return box;
    }

    private static byte[] BuildFullBox(string fourCc, byte version, uint flags, byte[] payload)
    {
        byte[] fullPayload = new byte[4 + payload.Length];
        fullPayload[0] = version;
        fullPayload[1] = (byte)((flags >> 16) & 0xFF);
        fullPayload[2] = (byte)((flags >> 8) & 0xFF);
        fullPayload[3] = (byte)(flags & 0xFF);
        payload.CopyTo(fullPayload.AsSpan(4));
        return BuildBox(fourCc, fullPayload);
    }

    private static byte[] CreateSrgbTestIccProfile()
        => ReadColorContextBytes(new ColorContext(PixelFormats.Bgra32));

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

internal sealed class WebpWicFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> HasWebpWicDecoder = new(() =>
    {
        try
        {
            using var ms = new MemoryStream(ImagePipelineServiceTests.CreateSolidWebP(1, 1, 255, 127, 80));
            _ = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    });

    public WebpWicFactAttribute()
    {
        if (!HasWebpWicDecoder.Value)
            Skip = "Host OS does not have the Windows WebP WIC Image Extension installed (e.g., Windows Server CI).";
    }
}
