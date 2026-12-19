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
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);

            using var bg = new SolidBrush(Color.FromArgb(255, 13, 148, 136));
            graphics.FillEllipse(bg, 2, 2, 28, 28);

            using var ring = new Pen(Color.White, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            graphics.DrawArc(ring, 7, 7, 18, 18, 210, 260);

            using var dot = new SolidBrush(Color.White);
            graphics.FillEllipse(dot, 13, 13, 6, 6);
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
