using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;

namespace LocalSendShelf.System;

public sealed class TrayService : ITrayService
{
    private NotifyIcon? _tray;
    private ContextMenuStrip? _menu;
    private Icon? _icon;
    private bool _disposed;

    public event EventHandler? PrimaryClick;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? ExitRequested;

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tray != null) return;

        _icon = DrawIcon();
        _menu = new ContextMenuStrip();
        _menu.Items.Add("显示 / 隐藏面板", null, (_, _) => PrimaryClick?.Invoke(this, EventArgs.Empty));
        _menu.Items.Add("打开接收文件夹", null, (_, _) => OpenFolderRequested?.Invoke(this, EventArgs.Empty));
        _menu.Items.Add("设置...", null, (_, _) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _tray = new NotifyIcon { Text = AppConstants.AppName, Icon = _icon, ContextMenuStrip = _menu };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                PrimaryClick?.Invoke(this, EventArgs.Empty);
        };
        _tray.Visible = true;
    }

    public void UpdateStatusTooltip(string text)
    {
        if (_tray == null) return;
        if (string.IsNullOrWhiteSpace(text)) text = AppConstants.AppName;
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    public void ShowSubtleBalloonIfNeeded(string title, string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _tray?.ShowBalloonTip(3000, title, message, ToolTipIcon.None);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        _menu?.Dispose();
        _icon?.Dispose();
    }

    private static Icon DrawIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var tile = new GraphicsPath())
        using (var fill = new LinearGradientBrush(new Rectangle(0, 0, 32, 32),
                   Color.FromArgb(0, 180, 163), Color.FromArgb(0, 93, 194), 60f))
        using (var stroke = new Pen(Color.White, 3) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            tile.AddArc(1, 1, 14, 14, 180, 90);
            tile.AddArc(17, 1, 14, 14, 270, 90);
            tile.AddArc(17, 17, 14, 14, 0, 90);
            tile.AddArc(1, 17, 14, 14, 90, 90);
            tile.CloseFigure();
            graphics.FillPath(fill, tile);
            graphics.DrawLine(stroke, 16, 7, 16, 18);
            graphics.DrawLines(stroke, new Point[] { new(11, 14), new(16, 19), new(21, 14) });
            graphics.DrawLines(stroke, new Point[] { new(7, 20), new(7, 24), new(25, 24), new(25, 20) });
        }

        nint handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint handle);
}
