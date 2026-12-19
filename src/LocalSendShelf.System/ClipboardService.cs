using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using Wpf = System.Windows;

namespace LocalSendShelf.System;

public sealed class ClipboardService : IClipboardService
{
    public async Task CopyImageForWebAndSocialAsync(
        string compatibleFilePath, byte[] pngBytes, CancellationToken ct = default)
    {
        var image = await Task.Run(() => Decode(pngBytes), ct).ConfigureAwait(false);
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await OnStaAsync(() =>
                {
                    var data = CreateDataObject(image, pngBytes);
                    Wpf.Clipboard.SetDataObject(data, copy: true);
                }, ct).ConfigureAwait(false);
                return;
            }
            catch (ExternalException) when (attempt < 5)
            {
                await Task.Delay(30, ct).ConfigureAwait(false);
            }
        }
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
        data.SetData("PNG", new MemoryStream(pngBytes));
        return data;
    }

    private static Task OnStaAsync(Action action, CancellationToken ct)
    {
        if (Wpf.Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            return dispatcher.InvokeAsync(action, DispatcherPriority.Normal, ct).Task;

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
