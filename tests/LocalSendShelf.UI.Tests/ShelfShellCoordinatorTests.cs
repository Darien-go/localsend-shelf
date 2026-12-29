using System.IO;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;
using Xunit;

namespace LocalSendShelf.UI.Tests;

[Collection("UiStringsSequential")]
public sealed class ShelfShellCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _receiveDir;
    private readonly string _cacheDir;
    private readonly string _sessionPath;
    private readonly string _previousLanguage;

    public ShelfShellCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LocalSendShelf_CoordTests_" + Guid.NewGuid().ToString("N"));
        _receiveDir = Path.Combine(_tempDir, "Receive");
        _cacheDir = Path.Combine(_tempDir, "Cache");
        _sessionPath = Path.Combine(_tempDir, "session.json");
        Directory.CreateDirectory(_receiveDir);
        Directory.CreateDirectory(_cacheDir);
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

    private static void RunOnStaDispatcher(Func<Dispatcher, Task> body)
    {
        Exception? failure = null;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await body(dispatcher);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
            done.Set();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "STA test timed out.");
        if (failure != null)
            throw new AggregateException("STA test failed.", failure);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Condition was not satisfied within timeout.");
            await Task.Delay(25);
        }
    }

    private (ShelfShellCoordinator Coordinator, FakeHarness Harness) CreateCoordinator(AppSettings? initialSettings = null)
    {
        var harness = new FakeHarness(_receiveDir, initialSettings ?? new AppSettings
        {
            WatchDirectory = _receiveDir,
            IncludeNonImageFiles = true,
            UiLanguage = UiStrings.ZhCn
        });

        var coordinator = new ShelfShellCoordinator(
            harness.ImagePipeline,
            harness.Discovery,
            harness.FileWatcher,
            harness.Tray,
            harness.WindowIntegration,
            harness.DragDrop,
            harness.Clipboard,
            harness.FileSafety,
            harness.SettingsStore,
            () => harness.ShutdownCount++,
            sessionFilePath: _sessionPath,
            cacheDirectory: _cacheDir,
            createWindow: false);

        return (coordinator, harness);
    }

    [Fact]
    public void Copy_HeicImage_UsesCompatiblePathViaCopyImageFromFileAsync_AndNeverCallsRenderClipboardPngBytes()
    {
        string heicPath = Path.Combine(_receiveDir, "IMG_001.heic");
        string convertedJpgPath = Path.Combine(_cacheDir, "IMG_001.jpg");
        File.WriteAllBytes(heicPath, [1, 2, 3, 4]);
        File.WriteAllBytes(convertedJpgPath, [5, 6, 7, 8]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.ImagePipeline.CompatiblePathResolver = _ => convertedJpgPath;
            using (coordinator)
            {
                coordinator.Start();
                var added = coordinator.Session.Add(
                    [new PersistedShelfEntry(heicPath, 4, DateTimeOffset.UtcNow, false)], 4).Single();

                await coordinator.Copy(added);

                Assert.Equal(1, harness.ImagePipeline.EnsureCompatibleCalls);
                Assert.Equal(0, harness.ImagePipeline.RenderClipboardPngCalls);
                Assert.Single(harness.Clipboard.CopiedImageFilePaths);
                Assert.Equal(convertedJpgPath, harness.Clipboard.CopiedImageFilePaths[0]);
                Assert.Empty(harness.Clipboard.CopiedWebSocialPaths);
                Assert.Empty(harness.Clipboard.CopiedFileLists);
            }
        });
    }

    [Fact]
    public void Copy_NonHeicImage_UsesOriginalPathViaCopyImageFromFileAsync_AndNeverCallsRenderClipboardPngBytes()
    {
        string jpgPath = Path.Combine(_receiveDir, "photo.jpg");
        File.WriteAllBytes(jpgPath, [1, 2, 3]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            using (coordinator)
            {
                coordinator.Start();
                var added = coordinator.Session.Add(
                    [new PersistedShelfEntry(jpgPath, 3, DateTimeOffset.UtcNow, false)], 4).Single();

                await coordinator.Copy(added);

                Assert.Equal(0, harness.ImagePipeline.EnsureCompatibleCalls);
                Assert.Equal(0, harness.ImagePipeline.RenderClipboardPngCalls);
                Assert.Single(harness.Clipboard.CopiedImageFilePaths);
                Assert.Equal(jpgPath, harness.Clipboard.CopiedImageFilePaths[0]);
            }
        });
    }

    [Fact]
    public void Copy_NonImageFile_UsesCopyFilesAsync_AndSkipsImagePipeline()
    {
        string pdfPath = Path.Combine(_receiveDir, "slides.pdf");
        File.WriteAllBytes(pdfPath, [0x25, 0x50, 0x44, 0x46]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            using (coordinator)
            {
                coordinator.Start();
                var added = coordinator.Session.Add(
                    [new PersistedShelfEntry(pdfPath, 4, DateTimeOffset.UtcNow, false)], 4).Single();

                await coordinator.Copy(added);

                Assert.Equal(0, harness.ImagePipeline.EnsureCompatibleCalls);
                Assert.Equal(0, harness.ImagePipeline.RenderClipboardPngCalls);
                Assert.Empty(harness.Clipboard.CopiedImageFilePaths);
                Assert.Single(harness.Clipboard.CopiedFileLists);
                Assert.Equal([pdfPath], harness.Clipboard.CopiedFileLists[0]);
            }
        });
    }

    [Fact]
    public void Decode_NonImageFile_UsesTryExtractShellPreviewAsync_AndMarksReadyWhenNull()
    {
        string mp4Path = Path.Combine(_receiveDir, "demo.mp4");
        File.WriteAllBytes(mp4Path, [0, 0, 0, 1]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.ShellPreviewResult = null;
            using (coordinator)
            {
                coordinator.Start();
                harness.FileWatcher.RaiseArrived(mp4Path, 4, DateTimeOffset.UtcNow);

                await WaitUntilAsync(() =>
                    coordinator.Session.Count == 1
                    && coordinator.Session.Tracked.Single().Item.Status == ShelfItemStatus.Ready);

                var item = coordinator.Session.Tracked.Single();
                Assert.False(item.Item.IsImage);
                Assert.Equal(ShelfItemStatus.Ready, item.Item.Status);
                Assert.Null(item.Item.ErrorMessage);
                Assert.Single(harness.FileSafety.ShellPreviewRequestedPaths);
                Assert.Equal(mp4Path, harness.FileSafety.ShellPreviewRequestedPaths[0]);
                Assert.Equal(0, harness.ImagePipeline.ThumbnailCalls);
            }
        });
    }

    [Fact]
    public void Decode_NonImageFile_WithThumbnailAndIconKinds_SetsPreviewKindCorrectly()
    {
        string mp4Path = Path.Combine(_receiveDir, "video.mp4");
        string docxPath = Path.Combine(_receiveDir, "spec.docx");
        string previewPng = Path.Combine(_cacheDir, "preview.png");
        File.WriteAllBytes(mp4Path, [0, 0, 0, 1]);
        File.WriteAllBytes(docxPath, [0, 0, 0, 2]);
        File.WriteAllBytes(previewPng, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.ShellPreviewWithKindResolver = path => path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                ? new ShellPreviewResult(previewPng, ShellPreviewKind.Thumbnail)
                : new ShellPreviewResult(previewPng, ShellPreviewKind.Icon);

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                harness.FileWatcher.RaiseArrived(mp4Path, 4, now);
                harness.FileWatcher.RaiseArrived(docxPath, 4, now.AddMilliseconds(200));

                await WaitUntilAsync(() =>
                    coordinator.Session.Count == 2
                    && coordinator.Session.Tracked.All(p => p.Item.Status == ShelfItemStatus.Ready));

                var video = coordinator.Session.Tracked.Single(p => p.Item.FileName == "video.mp4");
                var docx = coordinator.Session.Tracked.Single(p => p.Item.FileName == "spec.docx");

                Assert.Equal(CardPreviewKind.Thumbnail, video.PreviewKind);
                Assert.True(video.ShowFullBleedPreview);
                Assert.True(video.ShowVideoPlayOverlay);
                Assert.True(video.ShowTopLeftFormatTag);

                Assert.Equal(CardPreviewKind.Icon, docx.PreviewKind);
                Assert.True(docx.ShowIconPreview);
                Assert.False(docx.ShowFullBleedPreview);
                Assert.False(docx.ShowTopLeftFormatTag);
            }
        });
    }

    [Fact]
    public void Copy_ImageAndNonImage_SetsJustCopiedAndAutoResetsAfterDuration()
    {
        string jpgPath = Path.Combine(_receiveDir, "copied.jpg");
        string pdfPath = Path.Combine(_receiveDir, "copied.pdf");
        File.WriteAllBytes(jpgPath, [1, 2, 3]);
        File.WriteAllBytes(pdfPath, [4, 5, 6]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, _) = CreateCoordinator();
            coordinator.JustCopiedFeedbackDuration = TimeSpan.FromMilliseconds(80);

            using (coordinator)
            {
                coordinator.Start();
                var added = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(jpgPath, 3, DateTimeOffset.UtcNow, false),
                    new PersistedShelfEntry(pdfPath, 3, DateTimeOffset.UtcNow.AddSeconds(1), false)
                ], 4);

                await coordinator.Copy(added[0]);
                Assert.True(added[0].JustCopied);
                await WaitUntilAsync(() => !added[0].JustCopied, timeoutMs: 2000);
                Assert.False(added[0].JustCopied);

                await coordinator.Copy(added[1]);
                Assert.True(added[1].JustCopied);
                await WaitUntilAsync(() => !added[1].JustCopied, timeoutMs: 2000);
                Assert.False(added[1].JustCopied);
            }
        });
    }

    [Fact]
    public void Start_SubscribesTrayContextMenuRequested_AndUnsubscribesOnDispose()
    {
        RunOnStaDispatcher(_ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            Assert.Equal(0, harness.Tray.ContextMenuSubscribers);

            coordinator.Start();
            Assert.Equal(1, harness.Tray.ContextMenuSubscribers);

            coordinator.Dispose();
            Assert.Equal(0, harness.Tray.ContextMenuSubscribers);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void PrepareDrag_MixedHeicAndNonImage_ReturnsCompatibleJpegAndOriginalPdf()
    {
        string heicPath = Path.Combine(_receiveDir, "shot.heic");
        string convertedJpgPath = Path.Combine(_cacheDir, "shot.jpg");
        string pdfPath = Path.Combine(_receiveDir, "contract.pdf");
        File.WriteAllBytes(heicPath, [1, 2, 3]);
        File.WriteAllBytes(convertedJpgPath, [4, 5, 6]);
        File.WriteAllBytes(pdfPath, [7, 8, 9]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.ImagePipeline.CompatiblePathResolver = _ => convertedJpgPath;
            using (coordinator)
            {
                coordinator.Start();
                var added = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heicPath, 3, DateTimeOffset.UtcNow, false),
                    new PersistedShelfEntry(pdfPath, 3, DateTimeOffset.UtcNow.AddSeconds(1), false)
                ], 4);

                var (paths, missing, failed) = await coordinator.PrepareDrag(added.ToArray());

                Assert.Equal(0, missing);
                Assert.Equal(0, failed);
                Assert.Equal(2, paths.Length);
                Assert.Equal(convertedJpgPath, paths[0]);
                Assert.Equal(pdfPath, paths[1]);
                Assert.Equal(1, harness.ImagePipeline.EnsureCompatibleCalls);
            }
        });
    }

    [Fact]
    public void Start_AppliesLanguageAndIncludeNonImageSetting_AndRestoresMixedSnapshot()
    {
        string jpgPath = Path.Combine(_receiveDir, "pic.jpg");
        string pdfPath = Path.Combine(_receiveDir, "doc.pdf");
        File.WriteAllBytes(jpgPath, [1, 2]);
        File.WriteAllBytes(pdfPath, [3, 4]);

        var now = DateTimeOffset.UtcNow;
        ShelfSession.SaveSnapshotFile(_sessionPath,
        [
            new PersistedShelfEntry(jpgPath, 2, now, false),
            new PersistedShelfEntry(pdfPath, 2, now.AddSeconds(1), false)
        ]);

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                UiLanguage = UiStrings.EnUs
            });
            using (coordinator)
            {
                coordinator.Start();

                Assert.Equal(UiStrings.EnUs, UiStrings.ConfiguredLanguage);
                Assert.True(UiStrings.IsEnglish);
                Assert.Equal([true], harness.FileWatcher.IncludeNonImageHistory);
                Assert.Equal(2, coordinator.Session.Count);
                Assert.Contains("items", harness.Tray.LastTooltip ?? string.Empty);
            }
            return Task.CompletedTask;
        });

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = false,
                UiLanguage = UiStrings.ZhCn
            });
            using (coordinator)
            {
                coordinator.Start();

                Assert.Equal([false], harness.FileWatcher.IncludeNonImageHistory);
                Assert.Equal(1, coordinator.Session.Count);
                Assert.Equal("pic.jpg", coordinator.Session.Tracked.Single().Item.FileName);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void SaveSettings_WhenLanguageAndFilterChange_UpdatesUiStringsCallsRefreshLabelsAndWatcher()
    {
        RunOnStaDispatcher(_ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                UiLanguage = UiStrings.ZhCn
            });
            using (coordinator)
            {
                coordinator.Start();
                Assert.False(UiStrings.IsEnglish);
                Assert.Equal(0, harness.Tray.RefreshLabelsCalls);

                var updated = harness.SettingsStore.Current with
                {
                    UiLanguage = UiStrings.EnUs,
                    IncludeNonImageFiles = false
                };
                coordinator.SaveSettings(updated, _receiveDir);

                Assert.Equal(UiStrings.EnUs, UiStrings.ConfiguredLanguage);
                Assert.True(UiStrings.IsEnglish);
                Assert.Equal(1, harness.Tray.RefreshLabelsCalls);
                Assert.Equal([true, false], harness.FileWatcher.IncludeNonImageHistory);
                Assert.Contains("photo", harness.Tray.LastTooltip ?? string.Empty);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void Start_WithCorruptSnapshot_BacksUpSnapshotAndNotifiesUserInCurrentLanguage()
    {
        File.WriteAllText(_sessionPath, "{corrupt");

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                UiLanguage = UiStrings.EnUs
            });
            using (coordinator)
            {
                coordinator.Start();

                Assert.Single(harness.Tray.Balloons);
                Assert.Contains("corrupted and reset", harness.Tray.Balloons[0].Message);
                Assert.NotEmpty(Directory.GetFiles(_tempDir, "session.json.corrupt.*"));
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void Decode_VideoAndPdf_ExtractsMediaMetadataAndUpdatesBadges_WithoutBlockingWhenNull()
    {
        string mp4Path = Path.Combine(_receiveDir, "movie.mp4");
        string pdfPath = Path.Combine(_receiveDir, "manual.pdf");
        string nullMetaMp4 = Path.Combine(_receiveDir, "short.mkv");
        File.WriteAllBytes(mp4Path, [0, 0, 0, 1]);
        File.WriteAllBytes(pdfPath, [0x25, 0x50, 0x44, 0x46]);
        File.WriteAllBytes(nullMetaMp4, [0, 0, 0, 2]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.MediaMetadataResolver = path => Path.GetFileName(path) switch
            {
                "movie.mp4" => new FileMediaMetadata(Duration: new TimeSpan(1, 5, 12)),
                "manual.pdf" => new FileMediaMetadata(PageCount: 24),
                _ => null
            };

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                harness.FileWatcher.RaiseArrived(mp4Path, 4, now);
                harness.FileWatcher.RaiseArrived(pdfPath, 4, now.AddMilliseconds(100));
                harness.FileWatcher.RaiseArrived(nullMetaMp4, 4, now.AddMilliseconds(200));

                await WaitUntilAsync(() =>
                    coordinator.Session.Count == 3
                    && coordinator.Session.Tracked.All(p => p.Item.Status == ShelfItemStatus.Ready)
                    && coordinator.Session.Tracked.Single(p => p.Item.FileName == "movie.mp4").MediaBadgeText == "1:05:12"
                    && coordinator.Session.Tracked.Single(p => p.Item.FileName == "manual.pdf").MediaBadgeText == "24 页");

                var mkv = coordinator.Session.Tracked.Single(p => p.Item.FileName == "short.mkv");
                Assert.Equal(ShelfItemStatus.Ready, mkv.Item.Status);
                Assert.Null(mkv.MediaBadgeText);
                Assert.False(mkv.ShowMediaBadge);
            }
        });
    }

    [Fact]
    public void LivePhoto_RecycleRecyclesBothStillAndCompanionMov_AndManualRemoveNeverTracksForAutoRecycle()
    {
        string heic1 = Path.Combine(_receiveDir, "IMG_7001.HEIC");
        string mov1 = Path.Combine(_receiveDir, "IMG_7001.MOV");
        string heic2 = Path.Combine(_receiveDir, "IMG_7002.HEIC");
        string mov2 = Path.Combine(_receiveDir, "IMG_7002.MOV");
        File.WriteAllBytes(heic1, [1, 2, 3]);
        File.WriteAllBytes(mov1, [4, 5, 6]);
        File.WriteAllBytes(heic2, [7, 8, 9]);
        File.WriteAllBytes(mov2, [10, 11, 12]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                EnableAutoRecycleOriginals = true,
                AutoRecycleConfirmedByUser = true,
                AutoRecycleAuthorizedDirectory = _receiveDir,
                UiLanguage = UiStrings.ZhCn
            });

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;

                // Arrival via watcher pairs both Live Photos.
                harness.FileWatcher.RaiseArrived(heic1, 3, now);
                harness.FileWatcher.RaiseArrived(mov1, 3, now.AddMilliseconds(200));
                harness.FileWatcher.RaiseArrived(mov2, 3, now.AddMilliseconds(400));
                harness.FileWatcher.RaiseArrived(heic2, 3, now.AddMilliseconds(600));

                await WaitUntilAsync(() =>
                    coordinator.Session.Count == 2
                    && coordinator.Session.Tracked.All(p => p.Item.IsLivePhoto));

                var card1 = coordinator.Session.Tracked.Single(p => p.Item.FileName == "IMG_7001.HEIC");
                var card2 = coordinator.Session.Tracked.Single(p => p.Item.FileName == "IMG_7002.HEIC");

                // CopyLiveVideo copies the companion MOV via CopyFilesAsync.
                await coordinator.CopyLiveVideo(card1);
                Assert.Single(harness.Clipboard.CopiedFileLists);
                Assert.Equal([mov1], harness.Clipboard.CopiedFileLists[0]);

                // Recycling folded Live Photo card1 recycles BOTH still and companion MOV.
                await coordinator.Remove([card1], recycle: true);
                Assert.Contains(heic1, harness.FileSafety.RecycledPaths);
                Assert.Contains(mov1, harness.FileSafety.RecycledPaths);
                Assert.Equal(1, coordinator.Session.Count);

                // P0-1: Manual Remove(recycle: false) must NEVER enqueue either still or companion MOV for B-tier auto-recycle.
                await coordinator.Remove([card2], recycle: false);
                Assert.Equal(0, coordinator.Session.Count);
                Assert.False(coordinator.HiddenRecycleItems.ContainsKey(heic2));
                Assert.False(coordinator.HiddenRecycleItems.ContainsKey(mov2));
                Assert.Empty(coordinator.HiddenRecycleItems);

                // Persisted session.json must also contain neither file.
                var snapshot = ShelfSession.LoadSnapshotFile(_sessionPath);
                Assert.Equal(SnapshotLoadStatus.Loaded, snapshot.Status);
                Assert.Empty(snapshot.Entries);
            }
        });
    }

    [Fact]
    public void DismissExpiredFromShelfUi_TracksExpiredUnpinnedLivePhotoStillAndCompanionForAutoRecycle()
    {
        string heic = Path.Combine(_receiveDir, "IMG_EXP.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_EXP.MOV");
        string pinnedHeic = Path.Combine(_receiveDir, "IMG_KEEP.HEIC");
        string pinnedMov = Path.Combine(_receiveDir, "IMG_KEEP.MOV");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6]);
        File.WriteAllBytes(pinnedHeic, [7, 8, 9]);
        File.WriteAllBytes(pinnedMov, [10, 11, 12]);

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, _) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                EnableAutoDismissFromShelf = true,
                AutoDismissAfterMinutes = 30,
                EnableAutoRecycleOriginals = true,
                AutoRecycleConfirmedByUser = true,
                AutoRecycleAuthorizedDirectory = _receiveDir,
                UiLanguage = UiStrings.ZhCn
            });

            using (coordinator)
            {
                coordinator.Start();
                var expiredTime = DateTimeOffset.UtcNow.AddMinutes(-90);
                coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, expiredTime, IsPinned: false, FileLastWriteUtcTicks: 100, FileIdentityKey: "vol:IMG_EXP.HEIC"),
                    new PersistedShelfEntry(mov, 3, expiredTime.AddSeconds(1), IsPinned: false, FileLastWriteUtcTicks: 200, FileIdentityKey: "vol:IMG_EXP.MOV"),
                    new PersistedShelfEntry(pinnedHeic, 3, expiredTime, IsPinned: true, FileLastWriteUtcTicks: 300, FileIdentityKey: "vol:IMG_KEEP.HEIC"),
                    new PersistedShelfEntry(pinnedMov, 3, expiredTime.AddSeconds(1), IsPinned: true, FileLastWriteUtcTicks: 400, FileIdentityKey: "vol:IMG_KEEP.MOV")
                ], 4, groupLivePhotos: true);

                int dismissed = coordinator.DismissExpiredFromShelfUi();

                Assert.Equal(1, dismissed);
                Assert.Equal(1, coordinator.Session.Count);
                Assert.Equal(pinnedHeic, coordinator.Session.Tracked.Single().Item.OriginalPath);

                // Expired unpinned Live Photo still + companion MOV MUST be tracked in HiddenRecycleItems.
                Assert.True(coordinator.HiddenRecycleItems.ContainsKey(heic));
                Assert.True(coordinator.HiddenRecycleItems.ContainsKey(mov));
                Assert.Equal("vol:IMG_EXP.HEIC", coordinator.HiddenRecycleItems[heic].FileIdentityKey);
                Assert.Equal("vol:IMG_EXP.MOV", coordinator.HiddenRecycleItems[mov].FileIdentityKey);
                Assert.False(coordinator.HiddenRecycleItems.ContainsKey(pinnedHeic));
                Assert.False(coordinator.HiddenRecycleItems.ContainsKey(pinnedMov));
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ApplyLoadedSnapshot_StripsOutOfDirectoryAndNonMovLivePhotoCompanionPaths()
    {
        string outsideDir = Path.Combine(_tempDir, "Outside");
        Directory.CreateDirectory(outsideDir);

        string heicOutside = Path.Combine(_receiveDir, "IMG_OUT.HEIC");
        string movOutside = Path.Combine(outsideDir, "IMG_OUT.MOV");
        string heicBadExt = Path.Combine(_receiveDir, "IMG_BAD.HEIC");
        string exeInside = Path.Combine(_receiveDir, "IMG_BAD.exe");
        string heicValid = Path.Combine(_receiveDir, "IMG_OK.HEIC");
        string movValid = Path.Combine(_receiveDir, "IMG_OK.MOV");

        File.WriteAllBytes(heicOutside, [1]);
        File.WriteAllBytes(movOutside, [2]);
        File.WriteAllBytes(heicBadExt, [3]);
        File.WriteAllBytes(exeInside, [4]);
        File.WriteAllBytes(heicValid, [5]);
        File.WriteAllBytes(movValid, [6]);

        var now = DateTimeOffset.UtcNow;
        ShelfSession.SaveSnapshotFile(_sessionPath,
        [
            new PersistedShelfEntry(heicOutside, 1, now, false, false, 10, "vol:1", movOutside, 1, 11, "vol:out"),
            new PersistedShelfEntry(heicBadExt, 1, now.AddSeconds(1), false, false, 12, "vol:2", exeInside, 1, 13, "vol:exe"),
            new PersistedShelfEntry(heicValid, 1, now.AddSeconds(2), false, false, 14, "vol:3", movValid, 1, 15, "vol:ok")
        ]);

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, _) = CreateCoordinator();
            using (coordinator)
            {
                coordinator.Start();

                Assert.Equal(3, coordinator.Session.Count);

                var outCard = coordinator.Session.Tracked.Single(p => p.Item.OriginalPath == heicOutside);
                Assert.False(outCard.Item.IsLivePhoto);
                Assert.Null(outCard.Item.LivePhotoVideoPath);
                Assert.Equal(0, outCard.Item.LivePhotoVideoSizeBytes);
                Assert.Equal(0, outCard.Item.LivePhotoVideoLastWriteUtcTicks);
                Assert.Null(outCard.Item.LivePhotoVideoIdentityKey);

                var badExtCard = coordinator.Session.Tracked.Single(p => p.Item.OriginalPath == heicBadExt);
                Assert.False(badExtCard.Item.IsLivePhoto);
                Assert.Null(badExtCard.Item.LivePhotoVideoPath);
                Assert.Equal(0, badExtCard.Item.LivePhotoVideoSizeBytes);
                Assert.Null(badExtCard.Item.LivePhotoVideoIdentityKey);

                var okCard = coordinator.Session.Tracked.Single(p => p.Item.OriginalPath == heicValid);
                Assert.True(okCard.Item.IsLivePhoto);
                Assert.Equal(movValid, okCard.Item.LivePhotoVideoPath);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void PumpArrivals_AutoResetsCategoryFilterToAllWhenNewFileArrivesInDifferentCategory()
    {
        string mp4Path = Path.Combine(_receiveDir, "video1.mp4");
        string jpgPath = Path.Combine(_receiveDir, "photo1.jpg");
        string mp4Path2 = Path.Combine(_receiveDir, "video2.mp4");
        File.WriteAllBytes(mp4Path, [1, 2]);
        File.WriteAllBytes(jpgPath, [3, 4]);
        File.WriteAllBytes(mp4Path2, [5, 6]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                coordinator.Session.Add(
                [
                    new PersistedShelfEntry(mp4Path, 2, now, false),
                    new PersistedShelfEntry(Path.Combine(_receiveDir, "seed.pdf"), 2, now.AddSeconds(1), false)
                ], 4);

                coordinator.SetCategoryFilter(ShelfFileCategory.Video);
                Assert.Equal(ShelfFileCategory.Video, coordinator.Session.ActiveFilter);

                // Arriving another video keeps Video filter active.
                harness.FileWatcher.RaiseArrived(mp4Path2, 2, now.AddSeconds(2));
                await WaitUntilAsync(() => coordinator.Session.Count == 3);
                Assert.Equal(ShelfFileCategory.Video, coordinator.Session.ActiveFilter);

                // Arriving an image while filter is Video auto-resets filter to All.
                harness.FileWatcher.RaiseArrived(jpgPath, 2, now.AddSeconds(3));
                await WaitUntilAsync(() => coordinator.Session.Count == 4);
                Assert.Equal(ShelfFileCategory.All, coordinator.Session.ActiveFilter);
            }
        });
    }

    [Fact]
    public void LivePhoto_DisablingGroupLivePhotosUnfoldsExistingCards_AndManualSplitSurvivesRestart()
    {
        string heic1 = Path.Combine(_receiveDir, "IMG_TOGGLE.HEIC");
        string mov1 = Path.Combine(_receiveDir, "IMG_TOGGLE.MOV");
        string heic2 = Path.Combine(_receiveDir, "IMG_MANUAL.HEIC");
        string mov2 = Path.Combine(_receiveDir, "IMG_MANUAL.MOV");
        File.WriteAllBytes(heic1, [1, 2, 3]);
        File.WriteAllBytes(mov1, [4, 5, 6]);
        File.WriteAllBytes(heic2, [7, 8, 9]);
        File.WriteAllBytes(mov2, [10, 11, 12]);

        // Part 1: Toggling GroupLivePhotos from true -> false unfolds existing folded cards and enqueues MOV decode.
        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                UiLanguage = UiStrings.ZhCn
            });

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic1, 3, now, false),
                    new PersistedShelfEntry(mov1, 3, now.AddSeconds(1), false)
                ], 4, groupLivePhotos: true);

                Assert.Equal(1, coordinator.Session.Count);
                Assert.True(coordinator.Session.Tracked.Single().Item.IsLivePhoto);

                coordinator.SaveSettings(harness.SettingsStore.Current with { GroupLivePhotos = false }, _receiveDir);

                Assert.Equal(2, coordinator.Session.Count);
                Assert.DoesNotContain(coordinator.Session.Tracked, p => p.Item.IsLivePhoto);
                await WaitUntilAsync(() => harness.FileSafety.ShellPreviewRequestedPaths.Contains(mov1));
            }
        });

        // Part 2: Restoring a persisted folded entry while GroupLivePhotos == false unfolds it during restore.
        var restoreNow = DateTimeOffset.UtcNow;
        ShelfSession.SaveSnapshotFile(_sessionPath,
        [
            new PersistedShelfEntry(heic1, 3, restoreNow, false, false, 100, "vol:h1", mov1, 3, 200, "vol:m1")
        ]);

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, _) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = false,
                UiLanguage = UiStrings.ZhCn
            });

            using (coordinator)
            {
                coordinator.Start();
                Assert.Equal(2, coordinator.Session.Count);
                Assert.DoesNotContain(coordinator.Session.Tracked, p => p.Item.IsLivePhoto);
                Assert.Contains(coordinator.Session.Tracked, p => p.Item.OriginalPath == heic1);
                Assert.Contains(coordinator.Session.Tracked, p => p.Item.OriginalPath == mov1);
            }
            return Task.CompletedTask;
        });

        // Part 3: Manually splitting a Live Photo persists split state across restart even with GroupLivePhotos == true.
        File.Delete(_sessionPath);
        RunOnStaDispatcher(_ =>
        {
            var (coordinator, _) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                UiLanguage = UiStrings.ZhCn
            });

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                var added = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic2, 3, now, false),
                    new PersistedShelfEntry(mov2, 3, now.AddSeconds(1), false)
                ], 4, groupLivePhotos: true);
                var liveCard = Assert.Single(added);
                coordinator.SplitLivePhoto(liveCard);
                Assert.Equal(2, coordinator.Session.Count);
            } // Dispose flushes snapshot synchronously.
            return Task.CompletedTask;
        });

        RunOnStaDispatcher(_ =>
        {
            var (coordinator, _) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                UiLanguage = UiStrings.ZhCn
            });

            using (coordinator)
            {
                coordinator.Start();
                Assert.Equal(2, coordinator.Session.Count);
                Assert.DoesNotContain(coordinator.Session.Tracked, p => p.Item.IsLivePhoto);
                Assert.Contains(coordinator.Session.Tracked, p => p.Item.OriginalPath == heic2);
                Assert.Contains(coordinator.Session.Tracked, p => p.Item.OriginalPath == mov2);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void LivePhoto_PartialRecycle_StillFailsCompanionSucceeds_DetachesLiveBadge()
    {
        string heic = Path.Combine(_receiveDir, "IMG_PARTIAL.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_PARTIAL.MOV");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.MoveToRecycleBinResolver = path =>
                path.EndsWith(".MOV", StringComparison.OrdinalIgnoreCase);

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                var liveCard = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, now, false),
                    new PersistedShelfEntry(mov, 3, now.AddSeconds(1), false)
                ], 4, groupLivePhotos: true).Single();

                Assert.True(liveCard.Item.IsLivePhoto);

                await coordinator.Remove([liveCard], recycle: true);

                // Still card survives, but LIVE badge is detached because companion MOV was recycled.
                var surviving = Assert.Single(coordinator.Session.Tracked);
                Assert.Equal(heic, surviving.Item.OriginalPath);
                Assert.False(surviving.Item.IsLivePhoto);
                Assert.Null(surviving.Item.LivePhotoVideoPath);
                Assert.Equal("HEIC", surviving.TopLeftTagText);
                Assert.Contains("部分原文件", coordinator.LastNotificationMessage);
            }
        });
    }

    [Fact]
    public void AutoRecycleSweep_IncludesCompanionWithIdentityWhenStillLacksIdentity_AndDetachesZombieLiveBadge()
    {
        string heic = Path.Combine(_receiveDir, "IMG_SWEEP.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_SWEEP.MOV");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                EnableAutoRecycleOriginals = true,
                AutoRecycleConfirmedByUser = true,
                AutoRecycleAuthorizedDirectory = _receiveDir,
                UiLanguage = UiStrings.ZhCn
            });

            harness.FileSafety.AutoRecycleSweepHandler = (items, _) =>
            {
                // Simulate B-tier recycling only the companion MOV.
                foreach (var item in items)
                {
                    if (item.OriginalPath.Equals(mov, StringComparison.OrdinalIgnoreCase) && File.Exists(item.OriginalPath))
                    {
                        File.Delete(item.OriginalPath);
                        return 1;
                    }
                }
                return 0;
            };

            using (coordinator)
            {
                coordinator.Start();
                var oldTime = DateTimeOffset.UtcNow.AddHours(-30);
                // Still intentionally lacks identity, companion MOV has valid identity.
                var liveCard = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, oldTime, IsPinned: false, FileLastWriteUtcTicks: 0, FileIdentityKey: null),
                    new PersistedShelfEntry(mov, 3, oldTime.AddSeconds(1), IsPinned: false, FileLastWriteUtcTicks: 500, FileIdentityKey: "vol:mov")
                ], 4, groupLivePhotos: true).Single();

                Assert.True(liveCard.Item.IsLivePhoto);

                await coordinator.RunAutoRecycleSweepOnceAsync(CancellationToken.None);

                // Snapshot sent to safety service must include companion MOV and NOT the identity-less still.
                Assert.Contains(harness.FileSafety.LastSweepItems, i => i.OriginalPath == mov);
                Assert.DoesNotContain(harness.FileSafety.LastSweepItems, i => i.OriginalPath == heic);

                // Surviving visible still card must have its zombie LIVE badge detached.
                var surviving = Assert.Single(coordinator.Session.Tracked);
                Assert.Equal(heic, surviving.Item.OriginalPath);
                Assert.False(surviving.Item.IsLivePhoto);
                Assert.Null(surviving.Item.LivePhotoVideoPath);
            }
        });
    }

    [Fact]
    public void LivePhoto_SplitEnqueuesStandaloneMovForDecodeAndMetadata()
    {
        string heic = Path.Combine(_receiveDir, "IMG_8888.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_8888.MOV");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.MediaMetadataResolver = path =>
                path.EndsWith(".MOV", StringComparison.OrdinalIgnoreCase)
                    ? new FileMediaMetadata(Duration: TimeSpan.FromSeconds(3))
                    : null;

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                var added = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, now, false),
                    new PersistedShelfEntry(mov, 3, now.AddSeconds(1), false)
                ], 4, groupLivePhotos: true);

                var liveCard = Assert.Single(added);
                Assert.True(liveCard.Item.IsLivePhoto);

                coordinator.SplitLivePhoto(liveCard);

                await WaitUntilAsync(() =>
                    coordinator.Session.Count == 2
                    && coordinator.Session.Tracked.Single(p => p.Item.FileName == "IMG_8888.MOV").MediaBadgeText == "0:03");

                var standaloneMov = coordinator.Session.Tracked.Single(p => p.Item.FileName == "IMG_8888.MOV");
                Assert.Equal(ShelfItemStatus.Ready, standaloneMov.Item.Status);
                Assert.Contains(mov, harness.FileSafety.ShellPreviewRequestedPaths);
            }
        });
    }

    [Fact]
    public void OpenItemWithDefaultApp_OpensSafeMediaOffUiThread_BlocksUnsafeAndOutOfDirectoryPaths()
    {
        string outsideDir = Path.Combine(_tempDir, "OutsideOpen");
        Directory.CreateDirectory(outsideDir);

        string mp4Path = Path.Combine(_receiveDir, "clip.mp4");
        string pdfPath = Path.Combine(_receiveDir, "guide.pdf");
        string exePath = Path.Combine(_receiveDir, "setup.exe");
        string batPath = Path.Combine(_receiveDir, "script.bat");
        string outsidePdfPath = Path.Combine(outsideDir, "secret.pdf");
        string missingPdfPath = Path.Combine(_receiveDir, "missing.pdf");
        File.WriteAllBytes(mp4Path, [1]);
        File.WriteAllBytes(pdfPath, [2]);
        File.WriteAllBytes(exePath, [3]);
        File.WriteAllBytes(batPath, [4]);
        File.WriteAllBytes(outsidePdfPath, [5]);

        RunOnStaDispatcher(async _ =>
        {
            int uiThreadId = Environment.CurrentManagedThreadId;
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.OpenWithDefaultAppResult = true;

            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                var items = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(mp4Path, 1, now, false),
                    new PersistedShelfEntry(pdfPath, 1, now.AddSeconds(1), false),
                    new PersistedShelfEntry(exePath, 1, now.AddSeconds(2), false),
                    new PersistedShelfEntry(batPath, 1, now.AddSeconds(3), false)
                ], 4);

                Assert.True(await coordinator.OpenItemWithDefaultAppAsync(items[0]));
                Assert.NotEqual(uiThreadId, harness.FileSafety.LastOpenThreadId);
                Assert.True(await coordinator.OpenItemWithDefaultAppAsync(items[1]));
                Assert.Equal([mp4Path, pdfPath], harness.FileSafety.OpenedDefaultAppPaths);

                // Blocked extension in ZH.
                Assert.False(await coordinator.OpenItemWithDefaultAppAsync(items[2]));
                Assert.Contains("出于安全考虑", coordinator.LastNotificationMessage);

                // Blocked extension in EN (P2-2 accurate wording).
                UiStrings.SetLanguage(UiStrings.EnUs);
                Assert.False(await coordinator.OpenItemWithDefaultAppAsync(items[3]));
                Assert.Equal("Blocked for safety: this file type cannot be opened directly", coordinator.LastNotificationMessage);

                // P0-2: Out-of-directory path with safe extension must be rejected without calling OpenWithDefaultApp.
                Assert.False(await coordinator.OpenPathWithDefaultAppAsync(outsidePdfPath));
                Assert.Equal("Blocked for safety: this file type cannot be opened directly", coordinator.LastNotificationMessage);

                // Missing file fails fast without calling OpenWithDefaultApp.
                Assert.False(await coordinator.OpenPathWithDefaultAppAsync(missingPdfPath));
                Assert.Contains("Unable to open file", coordinator.LastNotificationMessage);

                // Blocked/out-of-dir/missing files must NEVER invoke IFileSafetyService.OpenWithDefaultApp.
                Assert.Equal([mp4Path, pdfPath], harness.FileSafety.OpenedDefaultAppPaths);

                // Background failure posts notification back to UI thread.
                harness.FileSafety.OpenWithDefaultAppResult = false;
                Assert.False(await coordinator.OpenItemWithDefaultAppAsync(items[0]));
                Assert.Contains("Unable to open file", coordinator.LastNotificationMessage);
            }
        });
    }

    [Fact]
    public void PumpArrivals_LivePhotoCompanionPairing_AutoResetsCategoryFilterToAllWhenFoldedCardHidden()
    {
        string heic = Path.Combine(_receiveDir, "IMG_FILTER.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_FILTER.MOV");
        string pdf = Path.Combine(_receiveDir, "notes.pdf");
        string heic2 = Path.Combine(_receiveDir, "IMG_FILTER2.HEIC");
        string mov2 = Path.Combine(_receiveDir, "IMG_FILTER2.MOV");
        string mp4 = Path.Combine(_receiveDir, "clip.mp4");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6]);
        File.WriteAllBytes(pdf, [7, 8, 9]);
        File.WriteAllBytes(heic2, [1, 2, 3]);
        File.WriteAllBytes(mov2, [4, 5, 6]);
        File.WriteAllBytes(mp4, [7, 8, 9]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            using (coordinator)
            {
                coordinator.Start();
                var now = DateTimeOffset.UtcNow;
                coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, now, false),
                    new PersistedShelfEntry(pdf, 3, now.AddSeconds(1), false),
                    new PersistedShelfEntry(heic2, 3, now.AddSeconds(2), false),
                    new PersistedShelfEntry(mp4, 3, now.AddSeconds(3), false)
                ], 10, groupLivePhotos: true);

                // Case 1: Filter is Document -> companion .MOV arrives within 15s and folds into .HEIC -> filter resets to All.
                coordinator.SetCategoryFilter(ShelfFileCategory.Document);
                Assert.Equal(ShelfFileCategory.Document, coordinator.Session.ActiveFilter);

                harness.FileWatcher.RaiseArrived(mov, 3, now.AddSeconds(4));

                await WaitUntilAsync(() =>
                    coordinator.Session.Tracked.Any(p => p.Item.OriginalPath == heic && p.Item.IsLivePhoto)
                    && coordinator.Session.ActiveFilter == ShelfFileCategory.All);

                Assert.Equal(ShelfFileCategory.All, coordinator.Session.ActiveFilter);
                var pairedCard = coordinator.Session.Tracked.Single(p => p.Item.OriginalPath == heic);
                Assert.True(pairedCard.Item.IsLivePhoto);
                Assert.Contains(coordinator.Session.Rows.OfType<PhotoRow>(), r => r.Col0 == pairedCard || r.Col1 == pairedCard);

                // Case 2: Filter is Video -> companion .MOV arrives within 15s and folds into .HEIC (Image card) -> filter resets to All.
                coordinator.SetCategoryFilter(ShelfFileCategory.Video);
                Assert.Equal(ShelfFileCategory.Video, coordinator.Session.ActiveFilter);

                harness.FileWatcher.RaiseArrived(mov2, 3, now.AddSeconds(5));

                await WaitUntilAsync(() =>
                    coordinator.Session.Tracked.Any(p => p.Item.OriginalPath == heic2 && p.Item.IsLivePhoto)
                    && coordinator.Session.ActiveFilter == ShelfFileCategory.All);

                Assert.Equal(ShelfFileCategory.All, coordinator.Session.ActiveFilter);
                var pairedCard2 = coordinator.Session.Tracked.Single(p => p.Item.OriginalPath == heic2);
                Assert.Contains(coordinator.Session.Rows.OfType<PhotoRow>(), r => r.Col0 == pairedCard2 || r.Col1 == pairedCard2);
            }
        });
    }

    [Fact]
    public void LivePhoto_PartialRecycle_StillSucceedsCompanionFails_PromotesSurvivingMovAndEnqueuesDecode()
    {
        string heic = Path.Combine(_receiveDir, "IMG_KEEP_MOV.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_KEEP_MOV.MOV");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6, 7]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator();
            harness.FileSafety.MoveToRecycleBinResolver = path =>
            {
                if (path.Equals(heic, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(path);
                    return true;
                }
                return false;
            };
            harness.FileSafety.MediaMetadataResolver = path =>
                path.Equals(mov, StringComparison.OrdinalIgnoreCase)
                    ? new FileMediaMetadata(Duration: TimeSpan.FromSeconds(3))
                    : null;

            using (coordinator)
            {
                coordinator.Start();
                var arrivedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
                var liveCard = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, arrivedAt, IsPinned: false, FileLastWriteUtcTicks: 111, FileIdentityKey: "vol:heic"),
                    new PersistedShelfEntry(mov, 4, arrivedAt.AddSeconds(1), IsPinned: false, FileLastWriteUtcTicks: 222, FileIdentityKey: "vol:mov")
                ], 4, groupLivePhotos: true).Single();

                Assert.True(liveCard.Item.IsLivePhoto);

                await coordinator.Remove([liveCard], recycle: true);

                Assert.False(File.Exists(heic));
                Assert.True(File.Exists(mov));
                Assert.DoesNotContain(coordinator.Session.Tracked, p => p.Item.OriginalPath == heic);

                var survivingMov = Assert.Single(coordinator.Session.Tracked);
                Assert.Equal(mov, survivingMov.Item.OriginalPath);
                Assert.Equal(ShelfFileCategory.Video, survivingMov.Item.Category);
                Assert.Equal(arrivedAt, survivingMov.Item.ArrivedAt);
                Assert.Equal("vol:mov", survivingMov.Item.FileIdentityKey);
                Assert.Equal(222, survivingMov.Item.FileLastWriteUtcTicks);
                Assert.True(survivingMov.IsLivePhotoSplit);
                Assert.Contains("部分原文件", coordinator.LastNotificationMessage);

                await WaitUntilAsync(() =>
                    harness.FileSafety.ShellPreviewRequestedPaths.Contains(mov)
                    && survivingMov.MediaBadgeText == "0:03");
            }
        });
    }

    [Fact]
    public void AutoRecycleSweep_StillRecycledCompanionSurvives_PromotesSurvivingMovForFutureSweeps()
    {
        string heic = Path.Combine(_receiveDir, "IMG_SWEEP_MOV.HEIC");
        string mov = Path.Combine(_receiveDir, "IMG_SWEEP_MOV.MOV");
        File.WriteAllBytes(heic, [1, 2, 3]);
        File.WriteAllBytes(mov, [4, 5, 6, 7]);

        RunOnStaDispatcher(async _ =>
        {
            var (coordinator, harness) = CreateCoordinator(new AppSettings
            {
                WatchDirectory = _receiveDir,
                IncludeNonImageFiles = true,
                GroupLivePhotos = true,
                EnableAutoRecycleOriginals = true,
                AutoRecycleConfirmedByUser = true,
                AutoRecycleAuthorizedDirectory = _receiveDir,
                UiLanguage = UiStrings.ZhCn
            });

            harness.FileSafety.AutoRecycleSweepHandler = (items, _) =>
            {
                // First sweep deletes only the still .HEIC and leaves .MOV on disk.
                foreach (var item in items)
                {
                    if (item.OriginalPath.Equals(heic, StringComparison.OrdinalIgnoreCase) && File.Exists(item.OriginalPath))
                    {
                        File.Delete(item.OriginalPath);
                        return 1;
                    }
                }
                return 0;
            };
            harness.FileSafety.MediaMetadataResolver = path =>
                path.Equals(mov, StringComparison.OrdinalIgnoreCase)
                    ? new FileMediaMetadata(Duration: TimeSpan.FromSeconds(4))
                    : null;

            using (coordinator)
            {
                coordinator.Start();
                var oldTime = DateTimeOffset.UtcNow.AddHours(-30);
                var liveCard = coordinator.Session.Add(
                [
                    new PersistedShelfEntry(heic, 3, oldTime, IsPinned: false, FileLastWriteUtcTicks: 100, FileIdentityKey: "vol:heic"),
                    new PersistedShelfEntry(mov, 4, oldTime.AddSeconds(1), IsPinned: false, FileLastWriteUtcTicks: 200, FileIdentityKey: "vol:mov")
                ], 4, groupLivePhotos: true).Single();

                Assert.True(liveCard.Item.IsLivePhoto);

                await coordinator.RunAutoRecycleSweepOnceAsync(CancellationToken.None);

                Assert.False(File.Exists(heic));
                Assert.True(File.Exists(mov));
                Assert.DoesNotContain(coordinator.Session.Tracked, p => p.Item.OriginalPath == heic);

                var survivingMov = Assert.Single(coordinator.Session.Tracked);
                Assert.Equal(mov, survivingMov.Item.OriginalPath);
                Assert.Equal(ShelfFileCategory.Video, survivingMov.Item.Category);
                Assert.Equal(oldTime, survivingMov.Item.ArrivedAt);
                Assert.Equal("vol:mov", survivingMov.Item.FileIdentityKey);
                Assert.Equal(200, survivingMov.Item.FileLastWriteUtcTicks);

                await WaitUntilAsync(() =>
                    harness.FileSafety.ShellPreviewRequestedPaths.Contains(mov)
                    && survivingMov.MediaBadgeText == "0:04");

                // Verify the promoted .MOV remains eligible in subsequent B-tier auto-recycle sweeps.
                await coordinator.RunAutoRecycleSweepOnceAsync(CancellationToken.None);
                var nextSweepMov = Assert.Single(harness.FileSafety.LastSweepItems, i => i.OriginalPath == mov);
                Assert.Equal("vol:mov", nextSweepMov.FileIdentityKey);
                Assert.Equal(200, nextSweepMov.FileLastWriteUtcTicks);
                Assert.Equal(oldTime, nextSweepMov.ArrivedAt);
            }
        });
    }

    private sealed class FakeHarness
    {
        public FakeImagePipeline ImagePipeline { get; } = new();
        public FakeDiscovery Discovery { get; }
        public FakeFileWatcher FileWatcher { get; } = new();
        public FakeTray Tray { get; } = new();
        public FakeWindowIntegration WindowIntegration { get; } = new();
        public FakeDragDrop DragDrop { get; } = new();
        public FakeClipboard Clipboard { get; } = new();
        public FakeFileSafety FileSafety { get; } = new();
        public FakeSettingsStore SettingsStore { get; }
        public int ShutdownCount { get; set; }

        public FakeHarness(string receiveDir, AppSettings settings)
        {
            Discovery = new FakeDiscovery(receiveDir);
            SettingsStore = new FakeSettingsStore(settings);
        }
    }

    private sealed class FakeImagePipeline : IImagePipelineService
    {
        public int ThumbnailCalls { get; private set; }
        public int EnsureCompatibleCalls { get; private set; }
        public int RenderClipboardPngCalls { get; private set; }
        public Func<string, string>? CompatiblePathResolver { get; set; }

        public Task<ThumbnailResult> GetOrCreateThumbnailAsync(string originalPath, int maxPixelSize = 320, CancellationToken ct = default)
        {
            ThumbnailCalls++;
            return Task.FromResult(new ThumbnailResult(originalPath, 100, 100, false));
        }

        public Task<string> EnsureCompatibleFileAsync(string originalPath, int jpegQuality = 92, CancellationToken ct = default)
        {
            EnsureCompatibleCalls++;
            return Task.FromResult(CompatiblePathResolver?.Invoke(originalPath) ?? originalPath);
        }

        public Task<byte[]> RenderClipboardPngBytesAsync(string originalPath, CancellationToken ct = default)
        {
            RenderClipboardPngCalls++;
            return Task.FromResult(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        public Task PurgeExpiredCacheAsync(long maxBytes, TimeSpan ttl, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class FakeDiscovery(string receiveDir) : ILocalSendDiscoveryService
    {
        public LocalSendDirectoryProbeResult DetectReceiveDirectory()
            => new(receiveDir, "Test probe", Directory.Exists(receiveDir));

        public string GetSystemDownloadsDirectory() => Path.Combine(receiveDir, "Downloads");
    }

    private sealed class FakeFileWatcher : IFileWatcherService
    {
        public event EventHandler<FileArrivedEventArgs>? ImageArrived;
        public string? CurrentDirectory { get; private set; }
        public List<bool> IncludeNonImageHistory { get; } = [];

        public void Start(string directoryPath) => CurrentDirectory = directoryPath;
        public void Stop() => CurrentDirectory = null;
        public void SetIncludeNonImageFiles(bool include) => IncludeNonImageHistory.Add(include);
        public void RaiseArrived(string path, long size, DateTimeOffset arrivedAt)
            => ImageArrived?.Invoke(this, new FileArrivedEventArgs(path, size, arrivedAt));
        public void Dispose() { }
    }

    private sealed class FakeTray : ITrayService
    {
        private EventHandler<(int ScreenX, int ScreenY)>? _contextMenuRequested;

        public event EventHandler? PrimaryClick { add { } remove { } }
        public event EventHandler? OpenFolderRequested { add { } remove { } }
        public event EventHandler? OpenSettingsRequested { add { } remove { } }
        public event EventHandler? ExitRequested { add { } remove { } }
        public event EventHandler<(int ScreenX, int ScreenY)>? ContextMenuRequested
        {
            add { _contextMenuRequested += value; ContextMenuSubscribers++; }
            remove { _contextMenuRequested -= value; ContextMenuSubscribers--; }
        }

        public int ContextMenuSubscribers { get; private set; }
        public int RefreshLabelsCalls { get; private set; }
        public string? LastTooltip { get; private set; }
        public List<(string Title, string Message)> Balloons { get; } = [];

        public void Initialize() { }
        public void UpdateStatusTooltip(string text) => LastTooltip = text;
        public void ShowSubtleBalloonIfNeeded(string title, string message) => Balloons.Add((title, message));
        public void RefreshLabels() => RefreshLabelsCalls++;
        public void Dispose() { }
    }

    private sealed class FakeWindowIntegration : IWindowIntegrationService
    {
        public void ConfigureShelfWindow(nint hwnd) { }
        public void ShowNoActivate(nint hwnd) { }
        public void HideWindow(nint hwnd) { }
        public void ApplyWin11Backdrop(nint hwnd, bool darkMode) { }
        public bool IsSystemDarkModeEnabled() => true;
        public (double Left, double Top) ComputeBottomRightAnchor(nint hwnd, double windowWidthDip, double windowHeightDip, double marginDip = 12) => (0, 0);
        public bool IsFullscreenAppActive() => false;
        public bool IsCursorOverTaskbarOrTrayOverflow() => false;
    }

    private sealed class FakeDragDrop : IDragDropService
    {
        public bool StartFileDrag(IReadOnlyList<string> filePaths) => true;
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public List<string> CopiedWebSocialPaths { get; } = [];
        public List<string> CopiedImageFilePaths { get; } = [];
        public List<IReadOnlyList<string>> CopiedFileLists { get; } = [];

        public Task CopyImageForWebAndSocialAsync(string compatibleFilePath, byte[] pngBytes, CancellationToken ct = default)
        {
            CopiedWebSocialPaths.Add(compatibleFilePath);
            return Task.CompletedTask;
        }

        public Task CopyImageFromFileAsync(string imageFilePath, CancellationToken ct = default)
        {
            CopiedImageFilePaths.Add(imageFilePath);
            return Task.CompletedTask;
        }

        public Task CopyFilesAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
        {
            CopiedFileLists.Add(filePaths.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFileSafety : IFileSafetyService
    {
        public string? ShellPreviewResult { get; set; }
        public Func<string, ShellPreviewResult?>? ShellPreviewWithKindResolver { get; set; }
        public Func<string, FileMediaMetadata?>? MediaMetadataResolver { get; set; }
        public Func<string, bool>? MoveToRecycleBinResolver { get; set; }
        public Func<IReadOnlyList<ShelfItem>, AppSettings, int>? AutoRecycleSweepHandler { get; set; }
        public bool OpenWithDefaultAppResult { get; set; } = true;
        public int LastOpenThreadId { get; private set; }
        public List<string> ShellPreviewRequestedPaths { get; } = [];
        public List<string> MediaMetadataRequestedPaths { get; } = [];
        public List<string> OpenedDefaultAppPaths { get; } = [];
        public List<string> RecycledPaths { get; } = [];
        public List<ShelfItem> LastSweepItems { get; } = [];

        public string? CaptureFileIdentity(string filePath) => "vol:" + Path.GetFileName(filePath);

        public Task<string?> TryExtractShellPreviewAsync(string filePath, string cacheRootDirectory, int maxPixelSize = 256, CancellationToken ct = default)
        {
            ShellPreviewRequestedPaths.Add(filePath);
            return Task.FromResult(ShellPreviewResult);
        }

        public Task<ShellPreviewResult?> TryExtractShellPreviewWithKindAsync(string filePath, string cacheRootDirectory, int maxPixelSize = 256, CancellationToken ct = default)
        {
            ShellPreviewRequestedPaths.Add(filePath);
            if (ShellPreviewWithKindResolver != null)
                return Task.FromResult(ShellPreviewWithKindResolver(filePath));
            return Task.FromResult(string.IsNullOrWhiteSpace(ShellPreviewResult)
                ? null
                : new ShellPreviewResult(ShellPreviewResult, ShellPreviewKind.Icon));
        }

        public Task<FileMediaMetadata?> TryExtractMediaMetadataAsync(string filePath, CancellationToken ct = default)
        {
            MediaMetadataRequestedPaths.Add(filePath);
            return Task.FromResult(MediaMetadataResolver?.Invoke(filePath));
        }

        public bool OpenWithDefaultApp(string filePath)
        {
            LastOpenThreadId = Environment.CurrentManagedThreadId;
            OpenedDefaultAppPaths.Add(filePath);
            return OpenWithDefaultAppResult;
        }

        public Task<bool> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default)
        {
            RecycledPaths.Add(filePath);
            return Task.FromResult(MoveToRecycleBinResolver?.Invoke(filePath) ?? true);
        }

        public Task<int> RunAutoRecycleSweepAsync(IEnumerable<ShelfItem> trackedItems, AppSettings settings, CancellationToken ct = default)
        {
            LastSweepItems.Clear();
            LastSweepItems.AddRange(trackedItems);
            return Task.FromResult(AutoRecycleSweepHandler?.Invoke(LastSweepItems, settings) ?? 0);
        }
        public void SetLaunchAtStartup(bool enabled, string executablePath) { }
        public void RevealInExplorer(string filePath) { }
        public void OpenFolder(string directoryPath) { }
    }

    private sealed class FakeSettingsStore(AppSettings initial) : ISettingsStore
    {
        public AppSettings Current { get; private set; } = initial;
        public AppSettings Load() => Current;
        public void Save(AppSettings settings) => Current = settings;
    }
}
