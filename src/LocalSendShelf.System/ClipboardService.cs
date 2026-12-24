using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Abstractions;
using GdiImaging = System.Drawing.Imaging;
using WinForms = System.Windows.Forms;
using Wpf = System.Windows;

namespace LocalSendShelf.System;

public sealed class ClipboardService : IClipboardService
{
    private static readonly SemaphoreSlim ClipboardGate = new(1, 1);

    public async Task CopyImageForWebAndSocialAsync(
        string compatibleFilePath, byte[] pngBytes, CancellationToken ct = default)
    {
        var image = await Task.Run(() => Decode(pngBytes), ct).ConfigureAwait(false);
        await ExecuteClipboardWriteAsync(() => SetImageAndPngOnSta(image, pngBytes), ct).ConfigureAwait(false);
    }

    public async Task CopyImageFromFileAsync(string imageFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageFilePath) || !File.Exists(imageFilePath))
            throw new FileNotFoundException("找不到要复制的图片文件。", imageFilePath);

        var (image, pngBytes) = await Task.Run(() => LoadImageSinglePass(imageFilePath), ct).ConfigureAwait(false);
        await ExecuteClipboardWriteAsync(() => SetImageAndPngOnSta(image, pngBytes), ct).ConfigureAwait(false);
    }

    public async Task CopyFilesAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (filePaths == null || filePaths.Count == 0)
            return;

        var dropList = BuildFileDropList(filePaths);
        if (dropList.Count == 0)
            return;

        await ExecuteClipboardWriteAsync(() =>
        {
            var data = CreateFileDropDataObject(dropList);
            Wpf.Clipboard.SetDataObject(data, copy: true);
        }, ct).ConfigureAwait(false);
    }

    internal static (BitmapSource Image, byte[] PngBytes) LoadImageSinglePass(string imageFilePath)
    {
        bool isPng = Path.GetExtension(imageFilePath).Equals(".png", StringComparison.OrdinalIgnoreCase);
        byte[]? originalPngBytes = isPng ? File.ReadAllBytes(imageFilePath) : null;

        BitmapSource image;
        if (originalPngBytes != null)
        {
            using var memoryStream = new MemoryStream(originalPngBytes, writable: false);
            var decoder = BitmapDecoder.Create(memoryStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            image = decoder.Frames[0];
        }
        else
        {
            using var fileStream = File.Open(imageFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var decoder = BitmapDecoder.Create(fileStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            image = decoder.Frames[0];
        }

        image.Freeze();
        byte[] pngBytes = originalPngBytes ?? EncodePng(image);
        return (image, pngBytes);
    }

    internal static BitmapSource Decode(byte[] pngBytes)
    {
        using var stream = new MemoryStream(pngBytes, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var image = decoder.Frames[0];
        image.Freeze();
        return image;
    }

    internal static Wpf.DataObject CreateDataObject(BitmapSource image, byte[] pngBytes)
    {
        var data = new Wpf.DataObject();
        data.SetImage(image);
        data.SetData("PNG", new MemoryStream(pngBytes, writable: false));
        return data;
    }

    private static void SetImageAndPngOnSta(BitmapSource image, byte[] pngBytes)
    {
        // Flush CF_BITMAP + PNG via WinForms DataObject on the transient STA thread so the OS clipboard
        // retains both GDI bitmap and raw PNG bytes reliably even after the background STA thread exits.
        using var gdiBitmap = CreateGdiBitmap(image);
        using var pngStream = new MemoryStream(pngBytes, writable: false);
        var data = new WinForms.DataObject();
        data.SetImage(gdiBitmap);
        data.SetData("PNG", pngStream);
        WinForms.Clipboard.SetDataObject(data, copy: true);
    }

    private static Bitmap CreateGdiBitmap(BitmapSource image)
    {
        BitmapSource source = image.Format == PixelFormats.Bgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);

        int width = source.PixelWidth;
        int height = source.PixelHeight;
        var gdiBitmap = new Bitmap(width, height, GdiImaging.PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, width, height);
        GdiImaging.BitmapData locked = gdiBitmap.LockBits(rect, GdiImaging.ImageLockMode.WriteOnly, GdiImaging.PixelFormat.Format32bppArgb);
        try
        {
            source.CopyPixels(Wpf.Int32Rect.Empty, locked.Scan0, checked(locked.Stride * height), locked.Stride);
        }
        finally
        {
            gdiBitmap.UnlockBits(locked);
        }

        return gdiBitmap;
    }

    internal static StringCollection BuildFileDropList(IReadOnlyList<string> filePaths)
    {
        var files = new StringCollection();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in filePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (File.Exists(fullPath) && seen.Add(fullPath))
                files.Add(fullPath);
        }

        return files;
    }

    internal static Wpf.DataObject CreateFileDropDataObject(StringCollection files)
    {
        var data = new Wpf.DataObject();
        data.SetFileDropList(files);
        return data;
    }

    private static byte[] EncodePng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    internal static async Task ExecuteClipboardWriteAsync(Action writeAction, CancellationToken ct)
    {
        await ClipboardGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await OnStaAsync(writeAction, ct).ConfigureAwait(false);
                    return;
                }
                catch (ExternalException) when (attempt < 5)
                {
                    await Task.Delay(30, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ClipboardGate.Release();
        }
    }

    private static Task OnStaAsync(Action action, CancellationToken ct)
    {
        // Always execute clipboard writes on a dedicated STA thread so retries/Flush never stall WPF UI rendering.
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                action();
                completion.TrySetResult();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { completion.TrySetCanceled(ct); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Name = "LocalSend Shelf Clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
