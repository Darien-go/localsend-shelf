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

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
