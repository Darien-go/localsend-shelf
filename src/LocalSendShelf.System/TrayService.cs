using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Localization;

namespace LocalSendShelf.System;

public sealed class TrayService : ITrayService
{
    private const string EmbeddedIconResourceName = "LocalSendShelf.System.Assets.LocalSendShelf.ico";
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private static readonly Color MenuBackgroundColor = Color.FromArgb(0xFF, 0x2B, 0x30, 0x3B);
    private static readonly Color MenuHoverColor = Color.FromArgb(0xFF, 0x2E, 0x34, 0x40);
    private static readonly Color MenuBorderColor = Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
    private static readonly Color MenuSeparatorColor = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Color MenuTextColor = Color.FromArgb(0xFF, 0xE5, 0xE7, 0xEB);
    private static readonly Color MenuDisabledTextColor = Color.FromArgb(0xFF, 0x8A, 0x93, 0xA6);

    private NotifyIcon? _tray;
    private ContextMenuStrip? _menu;
    private DarkTrayRenderer? _menuRenderer;
    private Font? _menuFont;
    private ToolStripMenuItem? _toggleItem;
    private ToolStripMenuItem? _openFolderItem;
    private ToolStripMenuItem? _settingsItem;
    private ToolStripMenuItem? _exitItem;
    private Icon? _icon;
    private EventHandler<(int ScreenX, int ScreenY)>? _contextMenuRequested;
    private bool _disposed;

    public event EventHandler? PrimaryClick;
    public event EventHandler? OpenFolderRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? ExitRequested;

    public event EventHandler<(int ScreenX, int ScreenY)>? ContextMenuRequested
    {
        add
        {
            _contextMenuRequested += value;
            SyncTrayContextMenuBinding();
        }
        remove
        {
            _contextMenuRequested -= value;
            SyncTrayContextMenuBinding();
        }
    }

    internal Icon? CurrentIcon => _icon;
    internal ContextMenuStrip? NativeContextMenu => _menu;
    internal bool IsNativeContextMenuAttached => _tray?.ContextMenuStrip != null;
    internal bool HasExternalContextMenuSubscriber => _contextMenuRequested != null;

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tray != null) return;

        _icon = LoadTrayIcon();
        _menuRenderer = new DarkTrayRenderer();
        _menuFont = CreateMenuFont();

        _menu = new ContextMenuStrip
        {
            Renderer = _menuRenderer,
            BackColor = MenuBackgroundColor,
            ForeColor = MenuTextColor,
            Font = _menuFont,
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Padding = new Padding(4),
            DropShadowEnabled = true
        };
        _menu.HandleCreated += OnMenuHandleCreated;

        _toggleItem = CreateMenuItem((_, _) => PrimaryClick?.Invoke(this, EventArgs.Empty));
        _openFolderItem = CreateMenuItem((_, _) => OpenFolderRequested?.Invoke(this, EventArgs.Empty));
        _settingsItem = CreateMenuItem((_, _) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty));
        _exitItem = CreateMenuItem((_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(_openFolderItem);
        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(new ToolStripSeparator { Margin = new Padding(6, 3, 6, 3) });
        _menu.Items.Add(_exitItem);

        ApplyLabels();
        UiStrings.LanguageChanged += OnLanguageChanged;

        _tray = new NotifyIcon
        {
            Text = AppConstants.AppName,
            Icon = _icon,
            ContextMenuStrip = HasExternalContextMenuSubscriber ? null : _menu
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                PrimaryClick?.Invoke(this, EventArgs.Empty);
        };
        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
                HandleRightClick(Cursor.Position.X, Cursor.Position.Y);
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

    internal bool HandleRightClick(int screenX, int screenY)
    {
        if (_disposed)
            return false;

        var handler = _contextMenuRequested;
        if (handler == null)
            return false;

        SyncTrayContextMenuBinding();
        handler.Invoke(this, (screenX, screenY));
        return true;
    }

    internal static Icon LoadTrayIcon(Size? targetSize = null)
    {
        Size size = ResolveIconSize(targetSize);
        if (TryLoadEmbeddedTrayIcon(size, out Icon? embedded) && embedded != null)
            return embedded;

        return (Icon)SystemIcons.Application.Clone();
    }

    internal static bool TryLoadEmbeddedTrayIcon(Size targetSize, out Icon? icon)
    {
        icon = null;
        try
        {
            Size size = ResolveIconSize(targetSize);
            var assembly = typeof(TrayService).Assembly;
            using Stream? stream = assembly.GetManifestResourceStream(EmbeddedIconResourceName);
            if (stream == null)
                return false;

            icon = new Icon(stream, size);
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("加载嵌入托盘图标失败：{0}", ex.Message);
            return false;
        }
    }

    private static Size ResolveIconSize(Size? targetSize)
    {
        Size candidate = targetSize ?? SystemInformation.SmallIconSize;
        if (candidate.Width <= 0 || candidate.Height <= 0)
            return new Size(16, 16);

        return candidate;
    }

    private static Font CreateMenuFont()
    {
        try
        {
            return new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        }
        catch (Exception)
        {
            return (Font)SystemFonts.MessageBoxFont!.Clone();
        }
    }

    private static ToolStripMenuItem CreateMenuItem(EventHandler onClick)
    {
        var item = new ToolStripMenuItem(string.Empty, null, onClick)
        {
            BackColor = MenuBackgroundColor,
            ForeColor = MenuTextColor,
            Padding = new Padding(8, 5, 12, 5)
        };
        return item;
    }

    private void SyncTrayContextMenuBinding()
    {
        if (_disposed || _tray == null)
            return;

        _tray.ContextMenuStrip = HasExternalContextMenuSubscriber ? null : _menu;
    }

    private void OnMenuHandleCreated(object? sender, EventArgs e)
    {
        if (sender is Control control && control.IsHandleCreated)
            ApplyDarkRoundedMenuChrome(control.Handle);
    }

    internal static void ApplyDarkRoundedMenuChrome(nint hwnd)
    {
        if (hwnd == 0)
            return;

        int dark = 1;
        int round = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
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
            _settingsItem.Text = UiStrings.T("设置…", "Settings…");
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
        _contextMenuRequested = null;
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip = null;
            _tray.Dispose();
            _tray = null;
        }
        if (_menu != null)
        {
            _menu.HandleCreated -= OnMenuHandleCreated;
            _menu.Dispose();
            _menu = null;
        }
        _menuRenderer = null;
        _menuFont?.Dispose();
        _menuFont = null;
        _toggleItem = null;
        _openFolderItem = null;
        _settingsItem = null;
        _exitItem = null;
        _icon?.Dispose();
        _icon = null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    internal sealed class DarkTrayColorTable : ProfessionalColorTable
    {
        public DarkTrayColorTable()
        {
            UseSystemColors = false;
        }

        public override Color ToolStripDropDownBackground => MenuBackgroundColor;
        public override Color MenuBorder => MenuBorderColor;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => MenuHoverColor;
        public override Color MenuItemSelectedGradientBegin => MenuHoverColor;
        public override Color MenuItemSelectedGradientEnd => MenuHoverColor;
        public override Color MenuItemPressedGradientBegin => MenuHoverColor;
        public override Color MenuItemPressedGradientEnd => MenuHoverColor;
        public override Color ImageMarginGradientBegin => MenuBackgroundColor;
        public override Color ImageMarginGradientMiddle => MenuBackgroundColor;
        public override Color ImageMarginGradientEnd => MenuBackgroundColor;
        public override Color SeparatorDark => MenuSeparatorColor;
        public override Color SeparatorLight => Color.Transparent;
    }

    internal sealed class DarkTrayRenderer : ToolStripProfessionalRenderer
    {
        public DarkTrayRenderer()
            : base(new DarkTrayColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(MenuBackgroundColor);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using var pen = new Pen(MenuBorderColor, 1f);
            e.Graphics.DrawRectangle(pen, rect);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var bounds = new Rectangle(4, 1, Math.Max(0, e.Item.Width - 8), Math.Max(0, e.Item.Height - 2));
            if (e.Item.Selected && e.Item.Enabled)
            {
                SmoothingMode previous = e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                try
                {
                    using var path = CreateRoundedRectPath(bounds, 5);
                    using var hoverBrush = new SolidBrush(MenuHoverColor);
                    e.Graphics.FillPath(hoverBrush, path);
                }
                finally
                {
                    e.Graphics.SmoothingMode = previous;
                }
            }
            else
            {
                using var bgBrush = new SolidBrush(MenuBackgroundColor);
                e.Graphics.FillRectangle(bgBrush, new Rectangle(Point.Empty, e.Item.Size));
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? MenuTextColor : MenuDisabledTextColor;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(MenuSeparatorColor, 1f);
            e.Graphics.DrawLine(pen, 8, y, Math.Max(8, e.Item.Width - 8), y);
        }

        private static GraphicsPath CreateRoundedRectPath(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            if (diameter <= 0)
            {
                path.AddRectangle(bounds);
                return path;
            }

            var arc = new Rectangle(bounds.Location, new Size(diameter, diameter));
            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - diameter;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - diameter;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
