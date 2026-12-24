using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Localization;

namespace LocalSendShelf.System;

public sealed class TrayService : ITrayService
{
    private NotifyIcon? _tray;
    private ContextMenuStrip? _menu;
    private ToolStripMenuItem? _toggleItem;
    private ToolStripMenuItem? _openFolderItem;
    private ToolStripMenuItem? _settingsItem;
    private ToolStripMenuItem? _exitItem;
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
        _toggleItem = new ToolStripMenuItem(string.Empty, null, (_, _) => PrimaryClick?.Invoke(this, EventArgs.Empty));
        _openFolderItem = new ToolStripMenuItem(string.Empty, null, (_, _) => OpenFolderRequested?.Invoke(this, EventArgs.Empty));
        _settingsItem = new ToolStripMenuItem(string.Empty, null, (_, _) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty));
        _exitItem = new ToolStripMenuItem(string.Empty, null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(_openFolderItem);
        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        ApplyLabels();
        UiStrings.LanguageChanged += OnLanguageChanged;

        _tray = new NotifyIcon { Text = AppConstants.AppName, Icon = _icon, ContextMenuStrip = _menu };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                PrimaryClick?.Invoke(this, EventArgs.Empty);
        };
        _tray.Visible = true;
    }

    public void RefreshLabels()
    {
        if (_disposed || _menu == null || _menu.IsDisposed)
            return;

        if (_menu.InvokeRequired)
        {
            try
            {
                _menu.BeginInvoke(ApplyLabels);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // Tray menu is shutting down.
            }
            return;
        }

        ApplyLabels();
    }

    internal IReadOnlyList<string> GetMenuItemTexts()
    {
        if (_toggleItem == null || _openFolderItem == null || _settingsItem == null || _exitItem == null)
            return [];

        return [_toggleItem.Text ?? string.Empty, _openFolderItem.Text ?? string.Empty, _settingsItem.Text ?? string.Empty, _exitItem.Text ?? string.Empty];
    }

    private void OnLanguageChanged() => RefreshLabels();

    private void ApplyLabels()
    {
        if (_disposed || _menu == null || _menu.IsDisposed)
            return;

        if (_toggleItem != null)
            _toggleItem.Text = UiStrings.T("显示 / 隐藏面板", "Show / Hide Shelf");
        if (_openFolderItem != null)
            _openFolderItem.Text = UiStrings.T("打开接收文件夹", "Open Receive Folder");
        if (_settingsItem != null)
            _settingsItem.Text = UiStrings.T("设置...", "Settings...");
        if (_exitItem != null)
            _exitItem.Text = UiStrings.T("退出", "Exit");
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
        UiStrings.LanguageChanged -= OnLanguageChanged;
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        _menu?.Dispose();
        _menu = null;
        _toggleItem = null;
        _openFolderItem = null;
        _settingsItem = null;
        _exitItem = null;
        _icon?.Dispose();
        _icon = null;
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
