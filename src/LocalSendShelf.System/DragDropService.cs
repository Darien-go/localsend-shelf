using System.IO;
using LocalSendShelf.Core.Abstractions;
using Wpf = System.Windows;

namespace LocalSendShelf.System;

public sealed class DragDropService : IDragDropService
{
    public bool StartFileDrag(IReadOnlyList<string> filePaths)
    {
        var existingPaths = filePaths.Where(File.Exists).Select(Path.GetFullPath).ToArray();
        if (existingPaths.Length == 0) return false;

        var app = Wpf.Application.Current;
        bool Drag()
        {
            Wpf.DependencyObject? source = app?.Windows.OfType<Wpf.Window>().FirstOrDefault(w => w.IsVisible);
            if (source == null) return false;
            var data = new Wpf.DataObject(Wpf.DataFormats.FileDrop, existingPaths);
            return Wpf.DragDrop.DoDragDrop(source, data, Wpf.DragDropEffects.Copy)
                != Wpf.DragDropEffects.None;
        }

        if (app != null)
            return !app.Dispatcher.HasShutdownStarted && app.Dispatcher.Invoke(Drag);
        return Thread.CurrentThread.GetApartmentState() == ApartmentState.STA && Drag();
    }
}
