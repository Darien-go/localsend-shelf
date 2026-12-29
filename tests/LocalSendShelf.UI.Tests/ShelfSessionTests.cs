using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;
using Xunit;

namespace LocalSendShelf.UI.Tests;

[CollectionDefinition("UiStringsSequential", DisableParallelization = true)]
public sealed class UiStringsCollectionDefinition;

[Collection("UiStringsSequential")]
public sealed class ShelfSessionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _previousLanguage;

    public ShelfSessionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LocalSendShelf_UITests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _previousLanguage = UiStrings.ConfiguredLanguage;
        UiStrings.SetLanguage(UiStrings.ZhCn);
    }

    public void Dispose()
    {
        UiStrings.SetLanguage(_previousLanguage);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void Add_ClustersFilesWithinBatchWindowIntoSingleBatchAndSplitsOutsideWindow()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);

        var added = session.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "a.jpg"), 1024, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "b.jpg"), 2048, t0.AddSeconds(3), false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "c.jpg"), 4096, t0.AddSeconds(12), false)
        ], windowSeconds: 4);

        Assert.Equal(3, added.Count);
        Assert.Equal(3, session.Count);

        var batches = session.Rows.OfType<ShelfBatchViewModel>().ToList();
        Assert.Equal(2, batches.Count);
        Assert.Single(batches[0].Photos);
        Assert.Equal("c.jpg", batches[0].Photos[0].Item.FileName);
        Assert.Equal(2, batches[1].Photos.Count);
        Assert.True(batches[1].CanDragAll);
    }

    [Fact]
    public void Add_HandlesClockRollbackWithoutSplittingBatchWhenWithinWindow()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow;

        session.Add([new PersistedShelfEntry(Path.Combine(_tempDir, "first.png"), 1000, t0, false)], windowSeconds: 4);

        // Simulate an NTP clock rollback of 2 seconds: still within 4s absolute window -> same batch.
        session.Add([new PersistedShelfEntry(Path.Combine(_tempDir, "rolled_back_near.png"), 1000, t0.AddSeconds(-2), false)], windowSeconds: 4);

        Assert.Single(session.Rows.OfType<ShelfBatchViewModel>());
        Assert.Equal(2, session.Rows.OfType<ShelfBatchViewModel>().Single().Photos.Count);

        // Simulate a large rollback of 30 seconds: outside 4s absolute window -> new batch.
        session.Add([new PersistedShelfEntry(Path.Combine(_tempDir, "rolled_back_far.png"), 1000, t0.AddSeconds(-30), false)], windowSeconds: 4);

        Assert.Equal(2, session.Rows.OfType<ShelfBatchViewModel>().Count());
    }

    [Fact]
    public void Add_PreservesPinStateWhenNewerArrivalReplacesExistingPath()
    {
        var session = new ShelfSession();
        string file = Path.Combine(_tempDir, "pinned.heic");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);

        var initial = session.Add([new PersistedShelfEntry(file, 100, t0, IsPinned: true)], 4).Single();
        Assert.True(initial.Item.IsPinned);

        var replaced = session.Add([new PersistedShelfEntry(file, 200, t0.AddSeconds(10), IsPinned: false)], 4).Single();
        Assert.Equal(1, session.Count);
        Assert.True(replaced.Item.IsPinned);
        Assert.Equal(200, replaced.Item.FileSizeBytes);
    }

    [Fact]
    public void SaveAndLoadSnapshotFile_RoundTripsMixedImagesAndNonImages()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-1);
        var entries = new[]
        {
            new PersistedShelfEntry(Path.Combine(_tempDir, "photo.heic"), 5000, t0, true, false, 12345, "vol:1"),
            new PersistedShelfEntry(Path.Combine(_tempDir, "report.pdf"), 82000, t0.AddSeconds(1), false, false, 12346, "vol:2"),
            new PersistedShelfEntry(Path.Combine(_tempDir, "clip.mp4"), 1500000, t0.AddSeconds(2), false, false, 12347, "vol:3")
        };
        session.Add(entries, 5);

        var hidden = new ShelfItem
        {
            Id = "hid1",
            BatchId = "hidden",
            OriginalPath = Path.Combine(_tempDir, "old.jpg"),
            FileName = "old.jpg",
            Extension = ".jpg",
            FileSizeBytes = 999,
            ArrivedAt = t0.AddHours(-3),
            FileLastWriteUtcTicks = 99999,
            FileIdentityKey = "vol:9"
        };

        string snapshotPath = Path.Combine(_tempDir, "session.json");
        var exported = session.ExportSnapshot([hidden]);
        Assert.True(ShelfSession.SaveSnapshotFile(snapshotPath, exported));

        var loaded = ShelfSession.LoadSnapshotFile(snapshotPath);
        Assert.Equal(SnapshotLoadStatus.Loaded, loaded.Status);
        Assert.Equal(4, loaded.Entries.Count);
        Assert.Contains(loaded.Entries, e => e.OriginalPath.EndsWith("report.pdf") && !e.DismissedFromShelf);
        Assert.Contains(loaded.Entries, e => e.OriginalPath.EndsWith("photo.heic") && e.IsPinned);
        Assert.Contains(loaded.Entries, e => e.OriginalPath.EndsWith("old.jpg") && e.DismissedFromShelf);
    }

    [Fact]
    public void LoadSnapshotFile_ReturnsCorruptForMalformedOrEmptyJson_AndBackupMovesFile()
    {
        string corruptPath = Path.Combine(_tempDir, "corrupt_session.json");
        File.WriteAllText(corruptPath, "{not valid json");

        var corruptResult = ShelfSession.LoadSnapshotFile(corruptPath);
        Assert.Equal(SnapshotLoadStatus.Corrupt, corruptResult.Status);

        string? backupPath = ShelfSession.BackupCorruptSnapshotFile(corruptPath);
        Assert.NotNull(backupPath);
        Assert.False(File.Exists(corruptPath));
        Assert.True(File.Exists(backupPath));

        string emptyPath = Path.Combine(_tempDir, "empty_session.json");
        File.WriteAllText(emptyPath, string.Empty);
        Assert.Equal(SnapshotLoadStatus.Corrupt, ShelfSession.LoadSnapshotFile(emptyPath).Status);

        string missingPath = Path.Combine(_tempDir, "does_not_exist.json");
        Assert.Equal(SnapshotLoadStatus.Missing, ShelfSession.LoadSnapshotFile(missingPath).Status);
    }

    [Fact]
    public void Remove_UpdatesRowsAndRemovesEmptyBatch()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow;
        var items = session.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "1.jpg"), 100, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "2.jpg"), 100, t0.AddSeconds(1), false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "3.jpg"), 100, t0.AddSeconds(2), false)
        ], 5);

        Assert.Equal(2, session.Rows.OfType<PhotoRow>().Count());

        session.Remove([items[1]]);
        var rows = session.Rows.OfType<PhotoRow>().ToList();
        Assert.Single(rows);
        Assert.Equal(items[0], rows[0].Col0);
        Assert.Equal(items[2], rows[0].Col1);

        session.Remove([items[0], items[2]]);
        Assert.Empty(session.Rows);
        Assert.Equal(0, session.Count);
    }

    [Fact]
    public void FindExpiredForDismiss_ExcludesPinnedAndUnexpiredItems()
    {
        var session = new ShelfSession();
        var now = DateTimeOffset.UtcNow;

        var expired = session.Add([new PersistedShelfEntry(Path.Combine(_tempDir, "old.jpg"), 10, now.AddMinutes(-90), false)], 4).Single();
        _ = session.Add([new PersistedShelfEntry(Path.Combine(_tempDir, "pinned_old.jpg"), 10, now.AddMinutes(-120), true)], 4).Single();
        _ = session.Add([new PersistedShelfEntry(Path.Combine(_tempDir, "fresh.pdf"), 10, now.AddMinutes(-10), false)], 4).Single();

        var found = session.FindExpiredForDismiss(TimeSpan.FromMinutes(60), now);
        Assert.Single(found);
        Assert.Equal(expired, found[0]);
    }

    private static BitmapImage CreateTestBitmap()
    {
        var bmp = new BitmapImage();
        var pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        using var ms = new MemoryStream(pngBytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    [Fact]
    public void PhotoViewModel_NonImageFile_ShowsBadgeAndMarksReadyEvenWhenPreviewIsNull()
    {
        var batch = new ShelfBatchViewModel(DateTimeOffset.UtcNow);
        var pdf = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "invoice.pdf"), 4096, DateTimeOffset.UtcNow, false));
        var noExt = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "README"), 512, DateTimeOffset.UtcNow, false));
        var longExt = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "archive.tarball"), 512, DateTimeOffset.UtcNow, false));

        Assert.True(pdf.IsNonImage);
        Assert.Equal(CardPreviewKind.Badge, pdf.PreviewKind);
        Assert.True(pdf.ShowFileBadge);
        Assert.False(pdf.ShowIconPreview);
        Assert.False(pdf.ShowFullBleedPreview);
        Assert.False(pdf.ShowPlaceholder);
        Assert.False(pdf.ShowTopLeftFormatTag);
        Assert.Equal("PDF", pdf.ExtensionBadge);
        Assert.Equal("PDF", pdf.TopLeftTagText);
        Assert.Equal("FILE", noExt.ExtensionBadge);
        Assert.Equal("TARBAL", longExt.ExtensionBadge);

        pdf.SetFilePreview(null, null, ShellPreviewKind.None);
        Assert.Equal(ShelfItemStatus.Ready, pdf.Item.Status);
        Assert.Null(pdf.Item.ErrorMessage);
        Assert.Equal(CardPreviewKind.Badge, pdf.PreviewKind);
        Assert.True(pdf.ShowFileBadge);
        Assert.False(pdf.ShowTopLeftFormatTag);
    }

    [Fact]
    public void PhotoViewModel_PreviewKindMapping_MapsThumbnailIconBadgeAndVideoPlayOverlay()
    {
        var batch = new ShelfBatchViewModel(DateTimeOffset.UtcNow);
        var preview = CreateTestBitmap();

        var video = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "clip.mp4"), 1024, DateTimeOffset.UtcNow, false));
        video.SetFilePreview("thumb.png", preview, ShellPreviewKind.Thumbnail);
        Assert.Equal(CardPreviewKind.Thumbnail, video.PreviewKind);
        Assert.True(video.IsVideo);
        Assert.True(video.ShowFullBleedPreview);
        Assert.True(video.ShowVideoPlayOverlay);
        Assert.True(video.ShowTopLeftFormatTag);
        Assert.False(video.ShowIconPreview);
        Assert.False(video.ShowFileBadge);

        var pdfThumb = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "deck.pdf"), 2048, DateTimeOffset.UtcNow, false));
        pdfThumb.SetFilePreview("pdf_thumb.png", preview, ShellPreviewKind.Thumbnail);
        Assert.Equal(CardPreviewKind.Thumbnail, pdfThumb.PreviewKind);
        Assert.False(pdfThumb.IsVideo);
        Assert.True(pdfThumb.ShowFullBleedPreview);
        Assert.False(pdfThumb.ShowVideoPlayOverlay);
        Assert.True(pdfThumb.ShowTopLeftFormatTag);

        var pdfIcon = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "notes.pdf"), 2048, DateTimeOffset.UtcNow, false));
        pdfIcon.SetFilePreview("pdf_icon.png", preview, ShellPreviewKind.Icon);
        Assert.Equal(CardPreviewKind.Icon, pdfIcon.PreviewKind);
        Assert.True(pdfIcon.ShowIconPreview);
        Assert.False(pdfIcon.ShowFullBleedPreview);
        Assert.False(pdfIcon.ShowFileBadge);
        Assert.False(pdfIcon.ShowTopLeftFormatTag);

        var heic = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "IMG_1.heic"), 4096, DateTimeOffset.UtcNow, false));
        Assert.Equal(CardPreviewKind.Photo, heic.PreviewKind);
        Assert.True(heic.ShowTopLeftFormatTag);
        Assert.Equal("HEIC", heic.TopLeftTagText);
    }

    [Theory]
    [InlineData(".mp4", true, "#A78BFA")]
    [InlineData(".mov", true, "#A78BFA")]
    [InlineData(".mkv", true, "#A78BFA")]
    [InlineData(".webm", true, "#A78BFA")]
    [InlineData(".avi", true, "#A78BFA")]
    [InlineData(".m4v", true, "#A78BFA")]
    [InlineData(".pdf", false, "#F87171")]
    [InlineData(".docx", false, "#60A5FA")]
    [InlineData(".zip", false, "#FBBF24")]
    [InlineData(".bin", false, "#9CA3AF")]
    public void PhotoViewModel_VideoExtensionsAndSemanticTagColors_MatchSpecification(
        string ext, bool expectedVideo, string expectedHex)
    {
        Assert.Equal(expectedVideo, PhotoViewModel.IsVideoExtension(ext));
        Assert.Equal(expectedHex, PhotoViewModel.ResolveFormatTagHex(isHeic: false, ext));
        Assert.Equal("#E5E7EB", PhotoViewModel.ResolveFormatTagHex(isHeic: true, ".heic"));
    }

    [Fact]
    public void PhotoViewModel_JustCopied_TogglesAndRespectsVersionedReset()
    {
        var batch = new ShelfBatchViewModel(DateTimeOffset.UtcNow);
        var photo = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "pic.jpg"), 100, DateTimeOffset.UtcNow, false));
        var notified = new List<string?>();
        photo.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Assert.False(photo.JustCopied);

        int v1 = photo.BeginCopiedFeedback();
        Assert.True(photo.JustCopied);
        Assert.Contains(nameof(PhotoViewModel.JustCopied), notified);

        int v2 = photo.BeginCopiedFeedback();
        Assert.True(photo.JustCopied);

        // Stale v1 reset must not clear v2.
        photo.EndCopiedFeedback(v1);
        Assert.True(photo.JustCopied);

        photo.EndCopiedFeedback(v2);
        Assert.False(photo.JustCopied);
    }

    [Fact]
    public void PhotoViewModel_FormatTime_FormatsTodayYesterdayAndOlderInZhAndEn()
    {
        var today = new DateTime(2026, 4, 15, 0, 0, 0);
        var todayTime = new DateTime(2026, 4, 15, 14, 30, 0);
        var yesterdayTime = new DateTime(2026, 4, 14, 9, 5, 0);
        var olderTime = new DateTime(2026, 3, 2, 18, 45, 0);

        UiStrings.SetLanguage(UiStrings.ZhCn);
        Assert.Equal("14:30", PhotoViewModel.FormatTime(todayTime, today));
        Assert.Equal("昨天 09:05", PhotoViewModel.FormatTime(yesterdayTime, today));
        Assert.Equal("03-02 18:45", PhotoViewModel.FormatTime(olderTime, today));

        UiStrings.SetLanguage(UiStrings.EnUs);
        Assert.Equal("14:30", PhotoViewModel.FormatTime(todayTime, today));
        Assert.Equal("Yest. 09:05", PhotoViewModel.FormatTime(yesterdayTime, today));
        Assert.Equal("Mar 2, 18:45", PhotoViewModel.FormatTime(olderTime, today));
    }

    [Fact]
    public void WindowTheme_ResolveUiFontFamilyName_AdaptsToLanguage()
    {
        Assert.Equal("Microsoft YaHei UI, Segoe UI", WindowTheme.ResolveUiFontFamilyName(isEnglish: false));
        Assert.Equal("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI", WindowTheme.ResolveUiFontFamilyName(isEnglish: true));
    }

    [Fact]
    public void RefreshLocalization_UpdatesBatchAndCardLabelsBetweenZhAndEn()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow;
        var items = session.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "a.jpg"), 100, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "b.pdf"), 200, t0.AddSeconds(1), false)
        ], 4);
        var batch = session.Rows.OfType<ShelfBatchViewModel>().Single();

        int batchNotifications = 0;
        int cardNotifications = 0;
        batch.PropertyChanged += (_, _) => batchNotifications++;
        items[1].PropertyChanged += (_, _) => cardNotifications++;

        UiStrings.SetLanguage(UiStrings.EnUs);
        session.RefreshLocalization();

        Assert.True(batchNotifications > 0);
        Assert.True(cardNotifications > 0);
        Assert.Contains("items", batch.Caption);
        Assert.Equal("Drag all (2)", batch.DragLabel);
        Assert.Equal("Copy", items[1].CopyActionLabel);
        Assert.Contains("Copy file", items[1].MenuCopyHeader);

        UiStrings.SetLanguage(UiStrings.ZhCn);
        session.RefreshLocalization();

        Assert.Contains("项", batch.Caption);
        Assert.Equal("拖出本轮全部 (2)", batch.DragLabel);
        Assert.Equal("复制", items[1].CopyActionLabel);
        Assert.Contains("复制文件", items[1].MenuCopyHeader);
    }

    [Fact]
    public void ShelfWindow_DetectMouseClick_CapturesShortTouchpadTapEdgeWithoutRepeatFire()
    {
        bool wasDown = false;

        // Touchpad short tap between polls: MSB=0 (already released), LSB=1 (edge pressed).
        Assert.True(ShelfWindow.DetectMouseClick(leftState: 0x0001, rightState: 0, ref wasDown));
        Assert.False(wasDown);

        // Next idle poll with no input does not fire.
        Assert.False(ShelfWindow.DetectMouseClick(leftState: 0, rightState: 0, ref wasDown));

        // Sustained hold across two polls fires once on press and never repeats while held.
        short heldDown = unchecked((short)0x8001);
        Assert.True(ShelfWindow.DetectMouseClick(leftState: heldDown, rightState: 0, ref wasDown));
        Assert.True(wasDown);

        short stillHeld = unchecked((short)0x8000);
        Assert.False(ShelfWindow.DetectMouseClick(leftState: stillHeld, rightState: 0, ref wasDown));
        Assert.True(wasDown);

        // Release resets wasDown.
        Assert.False(ShelfWindow.DetectMouseClick(leftState: 0, rightState: 0, ref wasDown));
        Assert.False(wasDown);
    }

    [Fact]
    public void WindowTheme_ShouldRefreshForWindowMessage_FiltersNonImmersiveColorSetSettings()
    {
        const int wmSettingChange = 0x001A;
        const int wmThemeChanged = 0x031A;
        const int wmPaint = 0x000F;

        Assert.True(WindowTheme.ShouldRefreshForWindowMessage(wmThemeChanged, 0));
        Assert.True(WindowTheme.ShouldRefreshForWindowMessage(wmSettingChange, 0));
        Assert.False(WindowTheme.ShouldRefreshForWindowMessage(wmPaint, 0));

        nint immersivePtr = Marshal.StringToHGlobalUni("ImmersiveColorSet");
        nint envPtr = Marshal.StringToHGlobalUni("Environment");
        try
        {
            Assert.True(WindowTheme.ShouldRefreshForWindowMessage(wmSettingChange, immersivePtr));
            Assert.False(WindowTheme.ShouldRefreshForWindowMessage(wmSettingChange, envPtr));
        }
        finally
        {
            Marshal.FreeHGlobal(immersivePtr);
            Marshal.FreeHGlobal(envPtr);
        }
    }

    [Fact]
    public void SettingsWindow_IsSystemDownloadsDirectory_MatchesRedirectedDownloadsPath()
    {
        string redirectedDownloads = Path.Combine(_tempDir, "CustomDownloads");
        string dedicatedLocalSend = Path.Combine(_tempDir, "LocalSendReceive");

        Assert.True(SettingsWindow.IsSystemDownloadsDirectory(redirectedDownloads, redirectedDownloads));
        Assert.True(SettingsWindow.IsSystemDownloadsDirectory(redirectedDownloads + Path.DirectorySeparatorChar, redirectedDownloads));
        Assert.False(SettingsWindow.IsSystemDownloadsDirectory(dedicatedLocalSend, redirectedDownloads));
    }

    [Fact]
    public void PhotoViewModel_MediaBadge_FormatsVideoDurationAndPdfPages_AndHidesWhileJustCopied()
    {
        var batch = new ShelfBatchViewModel(DateTimeOffset.UtcNow);
        var video = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "clip.mp4"), 1024, DateTimeOffset.UtcNow, false));
        var pdf = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "slides.pdf"), 2048, DateTimeOffset.UtcNow, false));
        var notified = new List<string?>();
        video.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        Assert.Null(video.MediaBadgeText);
        Assert.False(video.ShowMediaBadge);

        video.ApplyMediaMetadata(new FileMediaMetadata(Duration: TimeSpan.FromSeconds(32)));
        Assert.Equal("0:32", video.MediaBadgeText);
        Assert.True(video.ShowMediaBadge);
        Assert.Contains(nameof(PhotoViewModel.MediaBadgeText), notified);
        Assert.Contains(nameof(PhotoViewModel.ShowMediaBadge), notified);

        video.ApplyMediaMetadata(new FileMediaMetadata(Duration: new TimeSpan(0, 12, 5)));
        Assert.Equal("12:05", video.MediaBadgeText);

        video.ApplyMediaMetadata(new FileMediaMetadata(Duration: new TimeSpan(1, 5, 12)));
        Assert.Equal("1:05:12", video.MediaBadgeText);

        notified.Clear();
        int version = video.BeginCopiedFeedback();
        Assert.True(video.JustCopied);
        Assert.False(video.ShowMediaBadge);
        Assert.Contains(nameof(PhotoViewModel.ShowMediaBadge), notified);

        video.EndCopiedFeedback(version);
        Assert.False(video.JustCopied);
        Assert.True(video.ShowMediaBadge);

        UiStrings.SetLanguage(UiStrings.ZhCn);
        pdf.ApplyMediaMetadata(new FileMediaMetadata(PageCount: 12));
        Assert.Equal("12 页", pdf.MediaBadgeText);
        Assert.True(pdf.ShowMediaBadge);

        UiStrings.SetLanguage(UiStrings.EnUs);
        Assert.Equal("12p", pdf.MediaBadgeText);
    }

    [Fact]
    public void ShelfSession_CategoryFilter_HidesWhenSingleCategory_FiltersMixedBatches_AndResetsWhenEmpty()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-3);

        // Only images -> HasMultipleCategories must remain false.
        session.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "p1.jpg"), 100, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "p2.heic"), 200, t0.AddSeconds(1), false)
        ], windowSeconds: 4);

        Assert.False(session.HasMultipleCategories);
        Assert.Equal(2, session.TotalCount);
        Assert.Equal(2, session.ImageCount);
        Assert.Equal(0, session.VideoCount);

        // Add mixed types in same batch and a separate batch.
        var mixedAdded = session.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "v1.mp4"), 500, t0.AddSeconds(2), false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "d1.pdf"), 600, t0.AddSeconds(3), false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "a1.zip"), 700, t0.AddSeconds(20), false)
        ], windowSeconds: 4);

        Assert.True(session.HasMultipleCategories);
        Assert.Equal(5, session.TotalCount);
        Assert.Equal(2, session.ImageCount);
        Assert.Equal(1, session.VideoCount);
        Assert.Equal(1, session.DocumentCount);
        Assert.Equal(1, session.OtherCount);

        // Filter to Video -> only the batch with v1.mp4 appears, VisiblePhotos restricts Caption & CanDragAll.
        session.SetFilter(ShelfFileCategory.Video);
        Assert.Equal(ShelfFileCategory.Video, session.ActiveFilter);
        var videoBatches = session.Rows.OfType<ShelfBatchViewModel>().ToList();
        Assert.Single(videoBatches);
        Assert.Single(videoBatches[0].VisiblePhotos);
        Assert.Equal("v1.mp4", videoBatches[0].VisiblePhotos[0].Item.FileName);
        Assert.False(videoBatches[0].CanDragAll);
        Assert.Contains("1 项", videoBatches[0].Caption);
        Assert.Contains("当前筛选", videoBatches[0].DragAllTooltip);
        Assert.Contains("当前筛选", videoBatches[0].RemoveTooltip);
        Assert.Contains("当前筛选", videoBatches[0].RecycleTooltip);

        UiStrings.SetLanguage(UiStrings.EnUs);
        Assert.Contains("filtered visible", videoBatches[0].DragAllTooltip);
        Assert.Contains("filtered visible", videoBatches[0].RemoveTooltip);
        Assert.Contains("filtered visible", videoBatches[0].RecycleTooltip);
        UiStrings.SetLanguage(UiStrings.ZhCn);

        // Filter to Image -> batch has 2 images, so CanDragAll is true and Caption shows 2 photos.
        session.SetFilter(ShelfFileCategory.Image);
        var imageBatches = session.Rows.OfType<ShelfBatchViewModel>().ToList();
        Assert.Single(imageBatches);
        Assert.Equal(2, imageBatches[0].VisiblePhotos.Count);
        Assert.True(imageBatches[0].CanDragAll);
        Assert.Contains("2 张", imageBatches[0].Caption);

        // Switch to Video and remove the last video -> filter auto-resets to All.
        session.SetFilter(ShelfFileCategory.Video);
        var videoItem = mixedAdded.Single(p => p.Item.FileName == "v1.mp4");
        session.Remove([videoItem]);

        Assert.Equal(ShelfFileCategory.All, session.ActiveFilter);
        Assert.Equal(0, session.VideoCount);
        Assert.Equal(2, session.Rows.OfType<ShelfBatchViewModel>().Count());
        Assert.True(session.HasMultipleCategories);

        // Remove remaining document and other -> only images left -> HasMultipleCategories becomes false.
        session.Remove(session.Tracked.Where(p => p.Item.Category != ShelfFileCategory.Image).ToList());
        Assert.Equal(ShelfFileCategory.All, session.ActiveFilter);
        Assert.False(session.HasMultipleCategories);
    }

    [Fact]
    public void ShelfSession_LivePhotoPairing_PairsBidirectionally_RespectsLimitsAndSetting_AndSplitsCleanly()
    {
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);

        // 1) HEIC first, then short MOV -> folds into single LIVE card.
        var session1 = new ShelfSession();
        string heic1 = Path.Combine(_tempDir, "IMG_1001.HEIC");
        string mov1 = Path.Combine(_tempDir, "img_1001.mov");
        session1.Add([new PersistedShelfEntry(heic1, 2_000_000, t0, false, FileLastWriteUtcTicks: 100, FileIdentityKey: "vol:still")], 4, groupLivePhotos: true);
        var movAdded = session1.Add([new PersistedShelfEntry(mov1, 4_000_000, t0.AddSeconds(5), false, FileLastWriteUtcTicks: 200, FileIdentityKey: "vol:mov")], 4, groupLivePhotos: true, out bool mutated);

        Assert.True(mutated);
        Assert.Empty(movAdded);
        Assert.Equal(1, session1.Count);
        var live1 = session1.Tracked.Single();
        Assert.True(live1.Item.IsLivePhoto);
        Assert.Equal(mov1, live1.Item.LivePhotoVideoPath);
        Assert.Equal(4_000_000, live1.Item.LivePhotoVideoSizeBytes);
        Assert.Equal("vol:mov", live1.Item.LivePhotoVideoIdentityKey);
        Assert.True(live1.ShowTopLeftFormatTag);
        Assert.Equal("LIVE", live1.TopLeftTagText);
        Assert.False(session1.HasMultipleCategories);

        // Split restores standalone MOV card in same batch and prevents immediate re-pairing.
        var splitMov = session1.SplitLivePhoto(live1);
        Assert.NotNull(splitMov);
        Assert.False(live1.Item.IsLivePhoto);
        Assert.Equal("HEIC", live1.TopLeftTagText);
        Assert.Equal(2, session1.Count);
        Assert.Equal(live1.Batch, splitMov!.Batch);
        Assert.True(session1.HasMultipleCategories);

        // Re-adding MOV with newer timestamp must NOT re-pair because stem is in _splitLivePhotoStems.
        session1.Add([new PersistedShelfEntry(mov1, 4_000_000, t0.AddSeconds(7), false)], 4, groupLivePhotos: true);
        Assert.Equal(2, session1.Count);
        Assert.False(live1.Item.IsLivePhoto);

        // 2) MOV first, then HEIC -> folds into single LIVE card and preserves pin state.
        var session2 = new ShelfSession();
        string mov2 = Path.Combine(_tempDir, "IMG_2002.MOV");
        string heic2 = Path.Combine(_tempDir, "IMG_2002.heic");
        session2.Add([new PersistedShelfEntry(mov2, 3_500_000, t0, IsPinned: true, FileLastWriteUtcTicks: 300, FileIdentityKey: "vol:mov2")], 4, groupLivePhotos: true);
        Assert.Equal(1, session2.Count);
        var stillAdded = session2.Add([new PersistedShelfEntry(heic2, 1_800_000, t0.AddSeconds(8), IsPinned: false)], 4, groupLivePhotos: true);

        Assert.Single(stillAdded);
        Assert.Equal(1, session2.Count);
        var live2 = session2.Tracked.Single();
        Assert.Equal(heic2, live2.Item.OriginalPath);
        Assert.True(live2.Item.IsLivePhoto);
        Assert.Equal(mov2, live2.Item.LivePhotoVideoPath);
        Assert.True(live2.Item.IsPinned);

        // 3) MOV > 30 MB does NOT pair.
        var sessionBig = new ShelfSession();
        sessionBig.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "BIG_01.HEIC"), 2_000_000, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "BIG_01.MOV"), 31L * 1024 * 1024, t0.AddSeconds(1), false)
        ], 4, groupLivePhotos: true);
        Assert.Equal(2, sessionBig.Count);
        Assert.DoesNotContain(sessionBig.Tracked, p => p.Item.IsLivePhoto);

        // 4) Arrival gap > 15s does NOT pair.
        var sessionFar = new ShelfSession();
        sessionFar.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "FAR_01.HEIC"), 2_000_000, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "FAR_01.MOV"), 3_000_000, t0.AddSeconds(16), false)
        ], 4, groupLivePhotos: true);
        Assert.Equal(2, sessionFar.Count);
        Assert.DoesNotContain(sessionFar.Tracked, p => p.Item.IsLivePhoto);

        // 5) groupLivePhotos == false does NOT pair.
        var sessionDisabled = new ShelfSession();
        sessionDisabled.Add(
        [
            new PersistedShelfEntry(Path.Combine(_tempDir, "OFF_01.HEIC"), 2_000_000, t0, false),
            new PersistedShelfEntry(Path.Combine(_tempDir, "OFF_01.MOV"), 3_000_000, t0.AddSeconds(1), false)
        ], 4, groupLivePhotos: false);
        Assert.Equal(2, sessionDisabled.Count);
        Assert.DoesNotContain(sessionDisabled.Tracked, p => p.Item.IsLivePhoto);
    }

    [Fact]
    public void SnapshotPersistence_RoundTripsLivePhotoMetadata_AndLoadsLegacyJson()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-1);
        string heic = Path.Combine(_tempDir, "LIVE_99.HEIC");
        string mov = Path.Combine(_tempDir, "LIVE_99.MOV");
        session.Add(
        [
            new PersistedShelfEntry(heic, 2000, t0, false, FileLastWriteUtcTicks: 111, FileIdentityKey: "vol:h"),
            new PersistedShelfEntry(mov, 5000, t0.AddSeconds(1), false, FileLastWriteUtcTicks: 222, FileIdentityKey: "vol:m")
        ], 4, groupLivePhotos: true);

        string snapshotPath = Path.Combine(_tempDir, "live_session.json");
        Assert.True(ShelfSession.SaveSnapshotFile(snapshotPath, session.ExportSnapshot()));

        var loaded = ShelfSession.LoadSnapshotFile(snapshotPath);
        Assert.Equal(SnapshotLoadStatus.Loaded, loaded.Status);
        var entry = Assert.Single(loaded.Entries);
        Assert.Equal(mov, entry.LivePhotoVideoPath);
        Assert.Equal(5000, entry.LivePhotoVideoSizeBytes);
        Assert.Equal(222, entry.LivePhotoVideoLastWriteUtcTicks);
        Assert.Equal("vol:m", entry.LivePhotoVideoIdentityKey);

        // Legacy v1.0.0 JSON without LivePhotoVideo* properties must still deserialize cleanly.
        string legacyPath = Path.Combine(_tempDir, "legacy_session.json");
        File.WriteAllText(legacyPath,
            $$"""[{"OriginalPath":{{System.Text.Json.JsonSerializer.Serialize(heic)}},"FileSizeBytes":2000,"ArrivedAt":"2026-04-01T12:00:00+00:00","IsPinned":false,"DismissedFromShelf":false,"FileLastWriteUtcTicks":111,"FileIdentityKey":"vol:h"}]""");

        var legacyLoaded = ShelfSession.LoadSnapshotFile(legacyPath);
        Assert.Equal(SnapshotLoadStatus.Loaded, legacyLoaded.Status);
        var legacyEntry = Assert.Single(legacyLoaded.Entries);
        Assert.Null(legacyEntry.LivePhotoVideoPath);
        Assert.Equal(0, legacyEntry.LivePhotoVideoSizeBytes);
    }

    [Fact]
    public void PhotoViewModel_CanOpenPreview_AllowsMediaAndBlocksExecutables()
    {
        var batch = new ShelfBatchViewModel(DateTimeOffset.UtcNow);
        var mp4 = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "demo.mp4"), 100, DateTimeOffset.UtcNow, false));
        var pdf = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "doc.pdf"), 100, DateTimeOffset.UtcNow, false));
        var exe = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "installer.exe"), 100, DateTimeOffset.UtcNow, false));
        var bat = new PhotoViewModel(batch, new PersistedShelfEntry(Path.Combine(_tempDir, "run.bat"), 100, DateTimeOffset.UtcNow, false));

        Assert.True(mp4.CanOpenPreview);
        Assert.True(pdf.CanOpenPreview);
        Assert.False(exe.CanOpenPreview);
        Assert.False(bat.CanOpenPreview);
    }

    [Fact]
    public void LivePhoto_OversizedMovOverwritingFoldedCompanion_DetachesOldCompanionAndAddsStandaloneVideo()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);
        string heic = Path.Combine(_tempDir, "IMG_OVER.HEIC");
        string mov = Path.Combine(_tempDir, "IMG_OVER.MOV");

        session.Add(
        [
            new PersistedShelfEntry(heic, 2_000_000, t0, false, FileLastWriteUtcTicks: 100, FileIdentityKey: "vol:h"),
            new PersistedShelfEntry(mov, 3_000_000, t0.AddSeconds(1), false, FileLastWriteUtcTicks: 200, FileIdentityKey: "vol:m1")
        ], 4, groupLivePhotos: true);

        var folded = Assert.Single(session.Tracked);
        Assert.True(folded.Item.IsLivePhoto);

        // Now a >30 MB .MOV with the same stem arrives -> must detach old companion and appear as standalone video.
        var added = session.Add(
            [new PersistedShelfEntry(mov, 35L * 1024 * 1024, t0.AddSeconds(3), false, FileLastWriteUtcTicks: 300, FileIdentityKey: "vol:m2")],
            4,
            groupLivePhotos: true,
            out bool mutated);

        Assert.True(mutated);
        var standaloneMov = Assert.Single(added);
        Assert.Equal(mov, standaloneMov.Item.OriginalPath);
        Assert.Equal(35L * 1024 * 1024, standaloneMov.Item.FileSizeBytes);
        Assert.Equal(2, session.Count);
        Assert.False(folded.Item.IsLivePhoto);
        Assert.Null(folded.Item.LivePhotoVideoPath);
    }

    [Fact]
    public void LivePhoto_PairingStalePinnedMovIntoExistingStill_PreservesIsPinned()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-3);
        string mov = Path.Combine(_tempDir, "IMG_PIN.MOV");
        string heic = Path.Combine(_tempDir, "IMG_PIN.HEIC");

        // MOV arrives early and is pinned; HEIC arrives >15s later so they don't initially pair.
        session.Add([new PersistedShelfEntry(mov, 2_000_000, t0, IsPinned: true)], 4, groupLivePhotos: true);
        session.Add([new PersistedShelfEntry(heic, 1_500_000, t0.AddSeconds(30), IsPinned: false)], 4, groupLivePhotos: true);
        Assert.Equal(2, session.Count);

        // Newer MOV arrives within 15s of HEIC -> replaces stale pinned MOV and folds into still, preserving IsPinned = true.
        session.Add([new PersistedShelfEntry(mov, 2_100_000, t0.AddSeconds(32), IsPinned: false)], 4, groupLivePhotos: true, out bool mutated);

        Assert.True(mutated);
        var paired = Assert.Single(session.Tracked);
        Assert.Equal(heic, paired.Item.OriginalPath);
        Assert.True(paired.Item.IsLivePhoto);
        Assert.True(paired.Item.IsPinned);
    }

    [Fact]
    public void LivePhoto_SplitAllLivePhotos_UnfoldsAllFoldedCardsWithoutMarkingManualSplit()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);
        string h1 = Path.Combine(_tempDir, "A.HEIC");
        string m1 = Path.Combine(_tempDir, "A.MOV");
        string h2 = Path.Combine(_tempDir, "B.JPG");
        string m2 = Path.Combine(_tempDir, "B.MOV");

        session.Add(
        [
            new PersistedShelfEntry(h1, 1000, t0, IsPinned: true),
            new PersistedShelfEntry(m1, 2000, t0.AddSeconds(1), IsPinned: false),
            new PersistedShelfEntry(h2, 1000, t0.AddSeconds(2), IsPinned: false),
            new PersistedShelfEntry(m2, 2000, t0.AddSeconds(3), IsPinned: false)
        ], 10, groupLivePhotos: true);

        Assert.Equal(2, session.Count);
        Assert.All(session.Tracked, p => Assert.True(p.Item.IsLivePhoto));

        var unfolded = session.SplitAllLivePhotos();
        Assert.Equal(2, unfolded.Count);
        Assert.Equal(4, session.Count);
        Assert.DoesNotContain(session.Tracked, p => p.Item.IsLivePhoto);
        Assert.True(session.Tracked.Single(p => p.Item.OriginalPath == m1).Item.IsPinned);
        Assert.All(session.Tracked, p => Assert.False(p.IsLivePhotoSplit));
    }

    [Fact]
    public void LivePhoto_ManualSplit_PersistsLivePhotoSplitInSnapshotAndDoesNotRefoldOnReload()
    {
        var session1 = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-1);
        string heic = Path.Combine(_tempDir, "SPLIT_01.HEIC");
        string mov = Path.Combine(_tempDir, "SPLIT_01.MOV");

        session1.Add(
        [
            new PersistedShelfEntry(heic, 1000, t0, false),
            new PersistedShelfEntry(mov, 2000, t0.AddSeconds(1), false)
        ], 4, groupLivePhotos: true);

        var folded = Assert.Single(session1.Tracked);
        var splitMov = session1.SplitLivePhoto(folded);
        Assert.NotNull(splitMov);

        string snapshotPath = Path.Combine(_tempDir, "split_session.json");
        var exported = session1.ExportSnapshot();
        Assert.Equal(2, exported.Count);
        Assert.All(exported, e => Assert.True(e.LivePhotoSplit));
        Assert.True(ShelfSession.SaveSnapshotFile(snapshotPath, exported));

        // Reload into a brand-new session with groupLivePhotos=true -> must stay split!
        var loaded = ShelfSession.LoadSnapshotFile(snapshotPath);
        Assert.Equal(SnapshotLoadStatus.Loaded, loaded.Status);
        var session2 = new ShelfSession();
        session2.Add(loaded.Entries, 4, groupLivePhotos: true);

        Assert.Equal(2, session2.Count);
        Assert.DoesNotContain(session2.Tracked, p => p.Item.IsLivePhoto);
    }

    [Fact]
    public void Add_ReportsMutatedExistingCardWhenLivePhotoCompanionPairsOntoStill()
    {
        var session = new ShelfSession();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-1);
        string heic = Path.Combine(_tempDir, "PAIR_META.HEIC");
        string mov = Path.Combine(_tempDir, "PAIR_META.MOV");

        var stillCard = session.Add([new PersistedShelfEntry(heic, 2000, t0, false)], 4, groupLivePhotos: true).Single();

        var added = session.Add(
            [new PersistedShelfEntry(mov, 3000, t0.AddSeconds(2), false, FileLastWriteUtcTicks: 500, FileIdentityKey: "vol:mov")],
            4,
            groupLivePhotos: true,
            out bool mutated,
            out var mutatedExisting);

        Assert.True(mutated);
        Assert.Empty(added);
        var affected = Assert.Single(mutatedExisting);
        Assert.Same(stillCard, affected);
        Assert.Equal(ShelfFileCategory.Image, affected.Item.Category);
        Assert.True(affected.Item.IsLivePhoto);
    }

    [Fact]
    public void PromoteSurvivingLivePhotoCompanion_PreservesArrivalTimeIdentityAndSplitState()
    {
        var session = new ShelfSession();
        var arrivedAt = DateTimeOffset.UtcNow.AddHours(-25);
        string heic = Path.Combine(_tempDir, "SURVIVE.HEIC");
        string mov = Path.Combine(_tempDir, "SURVIVE.MOV");

        var folded = session.Add(
        [
            new PersistedShelfEntry(heic, 2000, arrivedAt, IsPinned: false, FileLastWriteUtcTicks: 100, FileIdentityKey: "vol:heic"),
            new PersistedShelfEntry(mov, 4500, arrivedAt.AddSeconds(1), IsPinned: false, FileLastWriteUtcTicks: 200, FileIdentityKey: "vol:mov")
        ], 4, groupLivePhotos: true).Single();

        var promoted = session.PromoteSurvivingLivePhotoCompanion(folded);
        Assert.NotNull(promoted);
        Assert.False(folded.Item.IsLivePhoto);
        Assert.Null(folded.Item.LivePhotoVideoPath);

        session.Remove([folded]);

        var remaining = Assert.Single(session.Tracked);
        Assert.Same(promoted, remaining);
        Assert.Equal(mov, remaining.Item.OriginalPath);
        Assert.Equal(4500, remaining.Item.FileSizeBytes);
        Assert.Equal(arrivedAt, remaining.Item.ArrivedAt);
        Assert.Equal(200, remaining.Item.FileLastWriteUtcTicks);
        Assert.Equal("vol:mov", remaining.Item.FileIdentityKey);
        Assert.Equal(ShelfFileCategory.Video, remaining.Item.Category);
        Assert.True(remaining.IsLivePhotoSplit);
    }
}
