using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    public void Drag_RejectsMissingFilesAndDirectories()
    {
        using var dir = new TempDirectory();
        var drag = new DragDropService();
        Assert.False(drag.StartFileDrag([]));
        Assert.False(drag.StartFileDrag([dir.Root, dir.FilePath("missing.jpg")]));
    }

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
