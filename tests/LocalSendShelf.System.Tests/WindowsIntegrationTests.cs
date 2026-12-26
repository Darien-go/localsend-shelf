using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Abstractions;
using Xunit;
using Wpf = System.Windows;

namespace LocalSendShelf.System.Tests;

public sealed class WindowsIntegrationTests
{
    [Fact]
    public Task ConfigureShelfWindow_RejectsMouseActivationAndUsesToolStyle() => RunStaAsync(() =>
    {
        using var source = new HwndSource(new HwndSourceParameters("LocalSendShelf-WindowTest")
        {
            WindowStyle = unchecked((int)0x80000000), // Hidden WS_POPUP
            ExtendedWindowStyle = 0x40000, // WS_EX_APPWINDOW
            Width = 100, Height = 100
        });
        var service = new WindowIntegrationService();
        var hwnd = source.Handle;
        service.ConfigureShelfWindow(hwnd);
        service.ConfigureShelfWindow(hwnd);
        var style = GetWindowLongPtrW(hwnd, -20);
        Assert.True((style & 0x08000080) == 0x08000080);
        Assert.True((style & 0x40000) == 0);
        Assert.Equal((nint)3, SendMessageW(hwnd, 0x0021, hwnd, 0));
        service.ApplyWin11Backdrop(hwnd, service.IsSystemDarkModeEnabled());
        var (x, y) = service.ComputeBottomRightAnchor(hwnd, 380, 460);
        var (left, top) = service.ComputeBottomRightAnchor(hwnd, 400, 500, 22);
        Assert.True(double.IsFinite(x) && double.IsFinite(y));
        Assert.Equal(x - 30, left, 5);
        Assert.Equal(y - 50, top, 5);
        service.HideWindow(hwnd);
    });

    [Fact]
    public void ComputePhysicalBottomRightRect_MixedDpiPrimaryWorkArea_PlacesInsidePrimaryBottomRight()
    {
        var primaryWorkArea = new WindowIntegrationService.Rect
        {
            Left = 0,
            Top = 0,
            Right = 2560,
            Bottom = 1380
        };

        var (left, top, width, height) = WindowIntegrationService.ComputePhysicalBottomRightRect(
            primaryWorkArea,
            targetDpi: 120,
            windowWidthDip: 420,
            windowHeightDip: 516,
            marginDip: 12);

        Assert.Equal(2020, left);
        Assert.Equal(720, top);
        Assert.Equal(525, width);
        Assert.Equal(645, height);
        Assert.True(left >= primaryWorkArea.Left);
        Assert.True(top >= primaryWorkArea.Top);
        Assert.Equal(2545, left + width);
        Assert.True(left + width <= primaryWorkArea.Right);
        Assert.Equal(1365, top + height);
        Assert.True(top + height <= primaryWorkArea.Bottom);
    }

    [Fact]
    public void ComputeBottomRightAnchorDip_MixedDpiWindowAndTarget_MapsBackToExactPhysicalOrigin()
    {
        var primaryWorkArea = new WindowIntegrationService.Rect
        {
            Left = 0,
            Top = 0,
            Right = 2560,
            Bottom = 1380
        };

        var (expectedXPx, expectedYPx, _, _) = WindowIntegrationService.ComputePhysicalBottomRightRect(
            primaryWorkArea,
            targetDpi: 120,
            windowWidthDip: 420,
            windowHeightDip: 516,
            marginDip: 12);

        var (leftDip, topDip) = WindowIntegrationService.ComputeBottomRightAnchorDip(
            primaryWorkArea,
            targetDpi: 120,
            windowDpi: 144,
            windowWidthDip: 420,
            windowHeightDip: 516,
            marginDip: 12);

        Assert.Equal(expectedXPx, leftDip * 144.0 / 96.0, 5);
        Assert.Equal(expectedYPx, topDip * 144.0 / 96.0, 5);

        // Verify same-DPI deltas remain exact even at fractional scaling such as 175% (168 DPI).
        var (x1, y1) = WindowIntegrationService.ComputeBottomRightAnchorDip(
            primaryWorkArea, targetDpi: 168, windowDpi: 168, windowWidthDip: 380, windowHeightDip: 460, marginDip: 12);
        var (x2, y2) = WindowIntegrationService.ComputeBottomRightAnchorDip(
            primaryWorkArea, targetDpi: 168, windowDpi: 168, windowWidthDip: 400, windowHeightDip: 500, marginDip: 22);
        Assert.Equal(x1 - 30, x2, 5);
        Assert.Equal(y1 - 50, y2, 5);
    }

    [Fact]
    public void ComputePhysicalBottomRightRect_NegativeOriginAndUndersizedWorkArea_ClampsWithoutTopLeftOverflow()
    {
        var negativeSecondary = new WindowIntegrationService.Rect
        {
            Left = -1920,
            Top = -1080,
            Right = 0,
            Bottom = -40
        };

        var (left, top, width, height) = WindowIntegrationService.ComputePhysicalBottomRightRect(
            negativeSecondary,
            targetDpi: 144,
            windowWidthDip: 420,
            windowHeightDip: 516,
            marginDip: 12);

        Assert.Equal(630, width);
        Assert.Equal(774, height);
        Assert.Equal(-648, left);
        Assert.Equal(-832, top);
        Assert.True(left >= negativeSecondary.Left);
        Assert.True(top >= negativeSecondary.Top);
        Assert.True(left + width <= negativeSecondary.Right);
        Assert.True(top + height <= negativeSecondary.Bottom);

        var tinyNegativeWorkArea = new WindowIntegrationService.Rect
        {
            Left = -1000,
            Top = -600,
            Right = -700,
            Bottom = -350
        };

        var (clampedLeft, clampedTop, clampedWidth, clampedHeight) =
            WindowIntegrationService.ComputePhysicalBottomRightRect(
                tinyNegativeWorkArea,
                targetDpi: 120,
                windowWidthDip: 420,
                windowHeightDip: 516,
                marginDip: 12);

        Assert.Equal(tinyNegativeWorkArea.Left, clampedLeft);
        Assert.Equal(tinyNegativeWorkArea.Top, clampedTop);
        Assert.Equal(525, clampedWidth);
        Assert.Equal(645, clampedHeight);

        var (clampedDipLeft, clampedDipTop) = WindowIntegrationService.ComputeBottomRightAnchorDip(
            tinyNegativeWorkArea,
            targetDpi: 120,
            windowDpi: 144,
            windowWidthDip: 420,
            windowHeightDip: 516,
            marginDip: 12);
        Assert.Equal(tinyNegativeWorkArea.Left, clampedDipLeft * 144.0 / 96.0, 5);
        Assert.Equal(tinyNegativeWorkArea.Top, clampedDipTop * 144.0 / 96.0, 5);
    }

    [Fact]
    public Task PositionBottomRightAndShowNoActivate_MovesOffsetWindowToTrayMonitorBottomRightWithoutStealingFocus() =>
        RunStaAsync(() =>
        {
            var service = new WindowIntegrationService();
            service.PositionBottomRightAndShowNoActivate(0, 420, 516, 12);

            using var source = new HwndSource(new HwndSourceParameters("LocalSendShelf-DpiPositionTest")
            {
                WindowStyle = unchecked((int)0x80000000), // Hidden WS_POPUP
                ExtendedWindowStyle = 0x40000, // WS_EX_APPWINDOW
                PositionX = 0,
                PositionY = 0,
                Width = 200,
                Height = 200
            });

            var hwnd = source.Handle;
            service.ConfigureShelfWindow(hwnd);

            nint trayHwnd = FindWindowW("Shell_TrayWnd", null);
            nint targetMonitor = trayHwnd != 0 ? MonitorFromWindow(trayHwnd, 1) : 0;
            if (targetMonitor == 0)
                targetMonitor = MonitorFromPoint(global::System.Drawing.Point.Empty, 1);

            var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            Assert.True(GetMonitorInfoW(targetMonitor, ref monitorInfo));

            // Intentionally move the hidden window away from the target bottom-right (e.g. off onto a secondary screen / offset origin).
            SetWindowPos(
                hwnd,
                0,
                monitorInfo.Work.Right + 160,
                monitorInfo.Work.Top - 80,
                260,
                260,
                0x0004 | 0x0010); // SWP_NOZORDER | SWP_NOACTIVATE

            try
            {
                service.PositionBottomRightAndShowNoActivate(hwnd, 420, 516, 12);

                Assert.True(GetWindowRect(hwnd, out var actual));
                Assert.NotEqual(hwnd, GetForegroundWindow());

                uint dpiX, dpiY;
                if (GetDpiForMonitor(targetMonitor, 0, out dpiX, out dpiY) != 0 || dpiX == 0 || dpiY == 0)
                {
                    uint fallback = GetDpiForWindow(hwnd);
                    if (fallback == 0) fallback = GetDpiForSystem();
                    dpiX = dpiY = fallback == 0 ? 96u : fallback;
                }

                var (expectedLeft, expectedTop, expectedWidth, expectedHeight) =
                    WindowIntegrationService.ComputePhysicalBottomRightRect(
                        monitorInfo.Work,
                        dpiX,
                        dpiY,
                        420,
                        516,
                        12);

                Assert.Equal(expectedLeft, actual.Left);
                Assert.Equal(expectedTop, actual.Top);
                Assert.Equal(expectedWidth, actual.Width);
                Assert.Equal(expectedHeight, actual.Height);
                Assert.True(actual.Left >= monitorInfo.Work.Left);
                Assert.True(actual.Top >= monitorInfo.Work.Top);
                if (expectedWidth <= monitorInfo.Work.Width)
                    Assert.True(actual.Right <= monitorInfo.Work.Right);
                if (expectedHeight <= monitorInfo.Work.Height)
                    Assert.True(actual.Bottom <= monitorInfo.Work.Bottom);
            }
            finally
            {
                service.HideWindow(hwnd);
            }
        });

    [Fact]
    public Task Clipboard_ContainsFrozenImageAndPngWithoutFileDrop() => RunStaAsync(() =>
    {
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 1, 2, 3, 255 }, 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var bytes = stream.ToArray();
        var image = ClipboardService.Decode(bytes);
        Assert.True(image.IsFrozen);
        var data = ClipboardService.CreateDataObject(image, bytes);
        Assert.True(data.ContainsImage());
        Assert.Equal(bytes, Assert.IsType<MemoryStream>(data.GetData("PNG")).ToArray());
        Assert.False(data.GetDataPresent(Wpf.DataFormats.FileDrop));
    });

    [Fact]
    public async Task Clipboard_CopyImageFromFileAsync_DecodesSinglePassAndWritesClipboard()
    {
        using var dir = new TempDirectory();
        var service = new ClipboardService();
        await Assert.ThrowsAsync<FileNotFoundException>(() => service.CopyImageFromFileAsync(dir.FilePath("missing.png")));

        var bitmap = BitmapSource.Create(4, 3, 96, 96, PixelFormats.Bgra32, null, new byte[4 * 3 * 4], 16);
        string pngPath = dir.FilePath("sample.png");
        using (var fs = File.Create(pngPath))
        {
            var pngEncoder = new PngBitmapEncoder();
            pngEncoder.Frames.Add(BitmapFrame.Create(bitmap));
            pngEncoder.Save(fs);
        }
        byte[] originalPngBytes = File.ReadAllBytes(pngPath);

        var (pngImage, reusedPngBytes) = ClipboardService.LoadImageSinglePass(pngPath);
        Assert.True(pngImage.IsFrozen);
        Assert.Equal(4, pngImage.PixelWidth);
        Assert.Equal(3, pngImage.PixelHeight);
        Assert.Equal(originalPngBytes, reusedPngBytes);

        string jpgPath = dir.FilePath("sample.jpg");
        using (var fs = File.Create(jpgPath))
        {
            var jpgEncoder = new JpegBitmapEncoder();
            jpgEncoder.Frames.Add(BitmapFrame.Create(bitmap));
            jpgEncoder.Save(fs);
        }

        var (jpgImage, encodedPngBytes) = ClipboardService.LoadImageSinglePass(jpgPath);
        Assert.True(jpgImage.IsFrozen);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, encodedPngBytes[..8]);

        await service.CopyImageFromFileAsync(pngPath);
        await RunStaAsync(() =>
        {
            Assert.True(Wpf.Clipboard.ContainsImage());
            Assert.True(Wpf.Clipboard.ContainsData("PNG"));
            var pastedPng = Assert.IsType<MemoryStream>(Wpf.Clipboard.GetData("PNG"));
            Assert.Equal(originalPngBytes, pastedPng.ToArray());
            Assert.False(Wpf.Clipboard.ContainsFileDropList());
        });
    }

    [Fact]
    public async Task Clipboard_CopyFilesAsync_FiltersExistingFilesAndSerializesConcurrentWrites()
    {
        using var dir = new TempDirectory();
        string fileA = dir.CreateFile("a.pdf");
        string fileB = dir.CreateFile("b.mp4");

        var filtered = ClipboardService.BuildFileDropList([fileA, fileA.ToUpperInvariant(), dir.Root, dir.FilePath("missing.txt"), "   ", fileB]);
        Assert.Equal(2, filtered.Count);
        Assert.Equal(fileA, filtered[0]);
        Assert.Equal(fileB, filtered[1]);

        var dropData = ClipboardService.CreateFileDropDataObject(filtered);
        Assert.True(dropData.ContainsFileDropList());

        var service = new ClipboardService();
        // Empty or missing-only input should be a safe no-op.
        await service.CopyFilesAsync([]);
        await service.CopyFilesAsync([dir.FilePath("nope.pdf"), dir.Root]);

        await service.CopyFilesAsync([fileA, fileB, dir.FilePath("nope.pdf")]);
        await RunStaAsync(() =>
        {
            Assert.True(Wpf.Clipboard.ContainsFileDropList());
            var list = Wpf.Clipboard.GetFileDropList();
            Assert.Equal(2, list.Count);
            Assert.Equal(fileA, list[0]);
            Assert.Equal(fileB, list[1]);
        });

        // Verify class-level semaphore serializes concurrent STA writes (max concurrency == 1).
        int active = 0;
        int maxConcurrent = 0;
        Task[] tasks = Enumerable.Range(0, 5).Select(_ => ClipboardService.ExecuteClipboardWriteAsync(() =>
        {
            int current = Interlocked.Increment(ref active);
            int observed;
            do
            {
                observed = maxConcurrent;
                if (current <= observed) break;
            } while (Interlocked.CompareExchange(ref maxConcurrent, current, observed) != observed);
            Thread.Sleep(25);
            Interlocked.Decrement(ref active);
        }, CancellationToken.None)).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void Drag_RejectsMissingFilesAndDirectories()
    {
        using var dir = new TempDirectory();
        var drag = new DragDropService();
        Assert.False(drag.StartFileDrag([]));
        Assert.False(drag.StartFileDrag([dir.Root, dir.FilePath("missing.jpg")]));
    }

    [Theory]
    [InlineData("Shell_TrayWnd", true)]
    [InlineData("shell_traywnd", true)]
    [InlineData("Shell_SecondaryTrayWnd", true)]
    [InlineData("NotifyIconOverflowWindow", true)]
    [InlineData("TopLevelWindowForOverflowXamlIsland", true)]
    [InlineData("TOPLEVELWINDOWFOROVERFLOWXAMLISLAND", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("CabinetWClass", false)]
    [InlineData("Progman", false)]
    [InlineData("Shell_TrayWnd_Extra", false)]
    public void IsTaskbarOrTrayOverflowClassName_MatchesKnownShellClassesOnly(string? className, bool expected)
    {
        Assert.Equal(expected, WindowIntegrationService.IsTaskbarOrTrayOverflowClassName(className));
    }

    [Fact]
    public void ContainsPoint_RespectsHalfOpenBoundsNegativeMonitorsAndEmptyRects()
    {
        var rect = new WindowIntegrationService.Rect { Left = 100, Top = 200, Right = 300, Bottom = 248 };
        Assert.True(WindowIntegrationService.ContainsPoint(rect, 100, 200));
        Assert.True(WindowIntegrationService.ContainsPoint(rect, 299, 247));
        Assert.False(WindowIntegrationService.ContainsPoint(rect, 99, 200));
        Assert.False(WindowIntegrationService.ContainsPoint(rect, 100, 199));
        Assert.False(WindowIntegrationService.ContainsPoint(rect, 300, 200));
        Assert.False(WindowIntegrationService.ContainsPoint(rect, 100, 248));
        Assert.False(WindowIntegrationService.ContainsPoint(rect, 300, 248));

        var secondary = new WindowIntegrationService.Rect { Left = -1920, Top = -48, Right = 0, Bottom = 0 };
        Assert.True(WindowIntegrationService.ContainsPoint(secondary, -1920, -48));
        Assert.True(WindowIntegrationService.ContainsPoint(secondary, -1, -1));
        Assert.False(WindowIntegrationService.ContainsPoint(secondary, 0, -1));

        var empty = new WindowIntegrationService.Rect { Left = 500, Top = 500, Right = 500, Bottom = 500 };
        Assert.False(WindowIntegrationService.ContainsPoint(empty, 500, 500));
    }

    [Fact]
    public void IsPointOverTaskbarOrTrayOverflow_EvaluatesRootClassAndVisibleCandidateRects()
    {
        var taskbarRect = new WindowIntegrationService.Rect { Left = 0, Top = 1032, Right = 1920, Bottom = 1080 };
        var secondaryRect = new WindowIntegrationService.Rect { Left = -1920, Top = 1032, Right = 0, Bottom = 1080 };
        var overflowRect = new WindowIntegrationService.Rect { Left = 1580, Top = 820, Right = 1760, Bottom = 1020 };

        // Direct root-window class hit (Win11 XAML overflow flyout) succeeds even without candidate bounds.
        Assert.True(WindowIntegrationService.IsPointOverTaskbarOrTrayOverflow(
            1650, 900, "TopLevelWindowForOverflowXamlIsland", []));

        // Hidden residual overflow window must NOT trigger a false positive.
        Assert.False(WindowIntegrationService.IsPointOverTaskbarOrTrayOverflow(
            1650, 900, "Chrome_WidgetWin_1",
            [
                ("TopLevelWindowForOverflowXamlIsland", false, overflowRect),
                ("NotifyIconOverflowWindow", false, overflowRect)
            ]));

        // Visible Win11 XAML overflow flyout hit (including second instance).
        Assert.True(WindowIntegrationService.IsPointOverTaskbarOrTrayOverflow(
            1650, 900, "ApplicationFrameWindow",
            [
                ("TopLevelWindowForOverflowXamlIsland", false, new WindowIntegrationService.Rect()),
                ("TopLevelWindowForOverflowXamlIsland", true, overflowRect)
            ]));

        // Visible secondary taskbar hit on negative monitor coordinates.
        Assert.True(WindowIntegrationService.IsPointOverTaskbarOrTrayOverflow(
            -500, 1050, null,
            [
                ("Shell_TrayWnd", true, taskbarRect),
                ("Shell_SecondaryTrayWnd", true, secondaryRect)
            ]));

        // Visible non-shell window covering the cursor does not match.
        Assert.False(WindowIntegrationService.IsPointOverTaskbarOrTrayOverflow(
            1650, 900, "CabinetWClass",
            [
                ("CabinetWClass", true, overflowRect),
                ("Shell_TrayWnd", true, taskbarRect)
            ]));
    }

    [Fact]
    public async Task IsCursorOverTaskbarOrTrayOverflow_LiveSmokeDoesNotThrow()
    {
        IWindowIntegrationService service = new WindowIntegrationService();
        _ = service.IsCursorOverTaskbarOrTrayOverflow();

        await RunStaAsync(() =>
        {
            _ = service.IsCursorOverTaskbarOrTrayOverflow();
        });
    }

    [Fact]
    public void BuildWindowChromePolishAttributes_AppliesExpectedDwmAttributesWithoutBackdrop()
    {
        const uint borderColor = 0x00403A36;
        const uint captionColor = 0x00241D1A;

        // Main shelf: dark mode + round corners + border only (no caption color, no ineffective Acrylic backdrop 38).
        var mainShelfAttrs = WindowIntegrationService.BuildWindowChromePolishAttributes(
            isMainShelf: true, borderColorRef: borderColor, captionColorRef: captionColor);
        Assert.Equal([(20, 1u), (33, 2u), (34, borderColor)], mainShelfAttrs);
        Assert.DoesNotContain(mainShelfAttrs, a => a.Attribute == 35);
        Assert.DoesNotContain(mainShelfAttrs, a => a.Attribute == 38);

        // Secondary window (e.g. SettingsWindow): dark mode + round corners + border + caption color, no backdrop 38.
        var settingsAttrs = WindowIntegrationService.BuildWindowChromePolishAttributes(
            isMainShelf: false, borderColorRef: borderColor, captionColorRef: captionColor);
        Assert.Equal([(20, 1u), (33, 2u), (34, borderColor), (35, captionColor)], settingsAttrs);
        Assert.DoesNotContain(settingsAttrs, a => a.Attribute == 38);

        // Zero color refs omit optional border/caption attributes.
        var minimalAttrs = WindowIntegrationService.BuildWindowChromePolishAttributes(
            isMainShelf: false, borderColorRef: 0, captionColorRef: 0);
        Assert.Equal([(20, 1u), (33, 2u)], minimalAttrs);
    }

    [Fact]
    public Task ApplyWindowChromePolish_ExecutesSafelyOnZeroAndRealHwnd() => RunStaAsync(() =>
    {
        IWindowIntegrationService service = new WindowIntegrationService();
        service.ApplyWindowChromePolish(0, isMainShelf: true, borderColorRef: 0x00403A36, captionColorRef: 0x00241D1A);

        using var source = new HwndSource(new HwndSourceParameters("LocalSendShelf-ChromePolishTest")
        {
            WindowStyle = unchecked((int)0x80000000),
            Width = 120,
            Height = 120
        });

        service.ApplyWindowChromePolish(source.Handle, isMainShelf: true, borderColorRef: 0x00403A36, captionColorRef: 0x00241D1A);
        service.ApplyWindowChromePolish(source.Handle, isMainShelf: false, borderColorRef: 0x00403A36, captionColorRef: 0x00241D1A);
        service.ApplyWindowChromePolish(source.Handle, isMainShelf: false, borderColorRef: 0, captionColorRef: 0);
    });

    [Fact]
    public Task TrayService_LoadsEmbeddedMultiSizeIcon_AppliesDarkMenu_AndDelegatesContextMenuRequested() => RunStaAsync(() =>
    {
        // Multi-size embedded ICO loads cleanly across DPI-scaled sizes.
        int[] expectedSizes = [16, 20, 24, 32, 48];
        foreach (int px in expectedSizes)
        {
            Assert.True(TrayService.TryLoadEmbeddedTrayIcon(new global::System.Drawing.Size(px, px), out var loaded));
            Assert.NotNull(loaded);
            using (loaded)
            {
                Assert.NotEqual(nint.Zero, loaded.Handle);
                Assert.Equal(px, loaded.Width);
                Assert.Equal(px, loaded.Height);
            }
        }

        using var tray = new TrayService();
        tray.Initialize();

        Assert.NotNull(tray.CurrentIcon);
        Assert.NotEqual(nint.Zero, tray.CurrentIcon.Handle);
        Assert.True(tray.CurrentIcon.Width > 0 && tray.CurrentIcon.Height > 0);

        // Without external subscribers, WinForms dark fallback menu is attached and styled.
        Assert.True(tray.IsNativeContextMenuAttached);
        Assert.NotNull(tray.NativeContextMenu);
        Assert.False(tray.NativeContextMenu.ShowImageMargin);
        Assert.IsType<TrayService.DarkTrayRenderer>(tray.NativeContextMenu.Renderer);
        Assert.Equal(global::System.Drawing.Color.FromArgb(0xFF, 0x2B, 0x30, 0x3B), tray.NativeContextMenu.BackColor);
        Assert.Equal(global::System.Drawing.Color.FromArgb(0xFF, 0xE5, 0xE7, 0xEB), tray.NativeContextMenu.ForeColor);

        var colorTable = new TrayService.DarkTrayColorTable();
        Assert.Equal(global::System.Drawing.Color.FromArgb(0xFF, 0x2B, 0x30, 0x3B), colorTable.ToolStripDropDownBackground);
        Assert.Equal(global::System.Drawing.Color.FromArgb(0xFF, 0x2E, 0x34, 0x40), colorTable.MenuItemSelected);
        Assert.Equal(global::System.Drawing.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF), colorTable.MenuBorder);
        Assert.False(tray.HandleRightClick(100, 200));

        // Subscribing to ContextMenuRequested suppresses WinForms menu and forwards coordinates.
        (int X, int Y)? captured = null;
        EventHandler<(int ScreenX, int ScreenY)> handler = (_, pt) => captured = pt;
        tray.ContextMenuRequested += handler;

        Assert.False(tray.IsNativeContextMenuAttached);
        Assert.True(tray.HandleRightClick(1640, 1020));
        Assert.Equal((1640, 1020), captured);

        // Unsubscribing re-attaches the dark WinForms fallback menu.
        tray.ContextMenuRequested -= handler;
        Assert.True(tray.IsNativeContextMenuAttached);
        Assert.False(tray.HandleRightClick(100, 200));

        // Pre-Initialize subscription also keeps native menu detached upon Initialize().
        using var preSubscribedTray = new TrayService();
        (int X, int Y)? preCaptured = null;
        preSubscribedTray.ContextMenuRequested += (_, pt) => preCaptured = pt;
        preSubscribedTray.Initialize();
        Assert.False(preSubscribedTray.IsNativeContextMenuAttached);
        Assert.True(preSubscribedTray.HandleRightClick(888, 999));
        Assert.Equal((888, 999), preCaptured);

        // Safe DWM rounded corner call on zero handle.
        TrayService.ApplyDarkRoundedMenuChrome(0);
    });

    private static Task RunStaAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public WindowIntegrationService.Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out WindowIntegrationService.Rect rect);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? className, string? windowName);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(global::System.Drawing.Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, uint dpiType, out uint dpiX, out uint dpiY);
}
