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
}
