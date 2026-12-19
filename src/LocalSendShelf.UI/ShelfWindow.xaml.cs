using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;

namespace LocalSendShelf.UI;

public partial class ShelfWindow : Window
{
    private readonly ShelfShellCoordinator _shell;
    private readonly IWindowIntegrationService _integration;
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private nint _handle;
    private int _timeoutSeconds;
    private long _lastActive;
    private bool _menuOpen, _dragging, _pressed;
    private int _operations;
    private int _toastSeq;
    private Point _origin;
    private PhotoViewModel[]? _candidate;
    internal bool IsPinned => KeepOpen.IsChecked == true;

    internal ShelfWindow(ShelfShellCoordinator shell, IWindowIntegrationService integration, IEnumerable rows)
    {
        _shell = shell;
        _integration = integration;
        InitializeComponent();
        Rows.ItemsSource = rows;
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            DismissToast(animated: true);
        };
        _idle.Tick += CheckIdle;
        Closed += (_, _) => { _idle.Stop(); _toastTimer.Stop(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        _integration.ConfigureShelfWindow(_handle);
        WindowTheme.Attach(this, _integration);
    }

    internal void Present()
    {
        _lastActive = Environment.TickCount64;
        if (IsVisible) return;
        (Left, Top) = _integration.ComputeBottomRightAnchor(_handle, Width, Height);
        // Keep WPF's visibility/layout in sync with the nonactivating native HWND.
        Show();
        _integration.ShowNoActivate(_handle);
        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var offset = new TranslateTransform();
            PanelRoot.RenderTransform = offset;
            offset.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            PanelRoot.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.76, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        }
        _pressed = IsAnyMouseButtonDown();
        _idle.Start();
    }

    internal void Collapse()
    {
        if (!IsVisible) return;
        _idle.Stop();
        _toastTimer.Stop();
        DismissToast(animated: false);
        CancelCandidate();
        _integration.HideWindow(_handle);
        Hide();
    }

    internal void Refresh(int count, string? directory, int timeoutSeconds)
    {
        _timeoutSeconds = timeoutSeconds;
        CountLabel.Text = count.ToString();
        CountBadge.Opacity = count == 0 ? 0.65 : 1.0;
        Empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = directory == null ? "请选择接收目录" : "等待接收照片";
        PathLabel.Text = directory == null ? "在设置中选择 LocalSend 接收文件夹" : $"正在监听  {directory}";
        PathLabel.ToolTip = directory;
        FolderButton.IsEnabled = directory != null;

        FooterPathLabel.Text = directory == null ? "未选择接收目录" : CompactPath(directory);
        FooterPathLabel.ToolTip = directory ?? "在设置中选择 LocalSend 接收文件夹";
        FooterFolderButton.IsEnabled = directory != null;
        WatchDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            directory == null ? "Warning" : "Success");
    }

    private static string CompactPath(string directory)
    {
        var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length <= 32) return trimmed;
        var name = Path.GetFileName(trimmed);
        var parent = Path.GetDirectoryName(trimmed);
        var parentName = string.IsNullOrEmpty(parent) ? null : Path.GetFileName(parent);
        if (!string.IsNullOrEmpty(parentName) && !string.IsNullOrEmpty(name))
            return $"…\\{parentName}\\{name}";
        return string.IsNullOrEmpty(name) ? trimmed : $"…\\{name}";
    }

    internal void Notify(string message)
    {
        _lastActive = Environment.TickCount64;
        int seq = ++_toastSeq;
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;

        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Toast.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            ToastOffset.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
        }
        else
        {
            Toast.BeginAnimation(OpacityProperty, null);
            ToastOffset.BeginAnimation(TranslateTransform.YProperty, null);
            Toast.Opacity = 1;
            ToastOffset.Y = 0;
        }

        _toastTimer.Stop();
        if (seq == _toastSeq) _toastTimer.Start();
    }

    private void DismissToast(bool animated)
    {
        int seq = ++_toastSeq;
        if (!animated || !SystemParameters.ClientAreaAnimation || Toast.Visibility != Visibility.Visible)
        {
            Toast.BeginAnimation(OpacityProperty, null);
            ToastOffset.BeginAnimation(TranslateTransform.YProperty, null);
            Toast.Opacity = 0;
            ToastOffset.Y = 8;
            Toast.Visibility = Visibility.Collapsed;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (seq == _toastSeq) Toast.Visibility = Visibility.Collapsed;
        };
        Toast.BeginAnimation(OpacityProperty, fade);
        ToastOffset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
    }

    private void CheckIdle(object? sender, EventArgs e)
    {
        bool down = IsAnyMouseButtonDown();
        bool click = down && !_pressed;
        _pressed = down;
        if (IsPinned || _dragging || _menuOpen || _operations > 0 || IsMouseOver || _candidate != null)
        {
            _lastActive = Environment.TickCount64;
            return;
        }

        // A taskbar click may itself be a tray toggle. Leave that click to the tray service.
        bool clickedOutsideAboveTaskbar = click && IsCursorOutsideAboveTaskbar();
        if (clickedOutsideAboveTaskbar
            || Environment.TickCount64 - _lastActive >= _timeoutSeconds * 1000L)
            Collapse();
    }

    private static bool IsAnyMouseButtonDown()
        => (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;

    private bool IsCursorOutsideAboveTaskbar()
    {
        if (_handle == 0 || !GetCursorPos(out var pt) || !GetWindowRect(_handle, out var rect))
            return false;
        bool inside = pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        return !inside && pt.Y < rect.Bottom + 10;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out NativeRect lpRect);

    private void MenuOpening(object sender, RoutedEventArgs e) => _menuOpen = true;
    private void MenuClosing(object sender, RoutedEventArgs e)
    {
        _menuOpen = false;
        _lastActive = Environment.TickCount64;
    }
    private void KeepOpenClick(object sender, RoutedEventArgs e) => _lastActive = Environment.TickCount64;
    private void HideClick(object sender, RoutedEventArgs e) => Collapse();
    private void SettingsClick(object sender, RoutedEventArgs e) => _shell.OpenSettingsDialog();
    private void FolderClick(object sender, RoutedEventArgs e) => _shell.OpenReceiveFolder();

    private static PhotoViewModel[] Selection(object sender) => ((FrameworkElement)sender).DataContext switch
    {
        PhotoViewModel photo => [photo],
        ShelfBatchViewModel batch => batch.Photos.ToArray(),
        _ => []
    };

    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        if (_dragging) return;
        _origin = e.GetPosition(this);
        _candidate = Selection(sender);
        if (!CaptureMouse()) _candidate = null;
        e.Handled = true;
    }

    private void CancelCandidate()
    {
        _candidate = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void OnPointerUp(object sender, MouseButtonEventArgs e) => CancelCandidate();

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (e.OriginalSource == this) _candidate = null;
        base.OnLostMouseCapture(e);
    }

    private async void OnPointerMove(object sender, MouseEventArgs e)
    {
        if (_candidate == null || _dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed) { CancelCandidate(); return; }
        Vector delta = e.GetPosition(this) - _origin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var photos = _candidate;
        _candidate = null;
        _dragging = true;
        try
        {
            var task = _shell.PrepareDrag(photos);
            if (await Task.WhenAny(task, Task.Delay(180)) != task) Notify("正在准备兼容图片，请保持按住…");
            var paths = await task;
            if (!IsVisible || paths.Length == 0) return;
            if (!IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed)
            {
                Notify("图片已就绪，请再次拖动");
                return;
            }
            // Transfer capture to OLE only for the original uninterrupted press.
            ReleaseMouseCapture();
            _toastTimer.Stop();
            DismissToast(animated: false);
            _shell.StartDrag(paths);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Notify("图片准备失败，请检查原图后重试"); }
        finally
        {
            CancelCandidate();
            _dragging = false;
            _lastActive = Environment.TickCount64;
        }
    }

    private async Task Run(Func<Task> action, string failure)
    {
        _operations++;
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception) { Notify(failure); }
        finally
        {
            _operations--;
            _lastActive = Environment.TickCount64;
        }
    }

    private async void CopyClick(object sender, RoutedEventArgs e) =>
        await Run(() => _shell.Copy(Selection(sender).Single()), "复制失败，请稍后重试");

    private void PinClick(object sender, RoutedEventArgs e) => _shell.TogglePin(Selection(sender).Single());

    private async void RemoveClick(object sender, RoutedEventArgs e) =>
        await Run(() => _shell.Remove(Selection(sender), false), "移出失败");

    private async void RecycleClick(object sender, RoutedEventArgs e) =>
        await Run(() => _shell.Remove(Selection(sender), true), "未能移入回收站，原图已保留");

    private void RevealClick(object sender, RoutedEventArgs e)
    {
        try { _shell.Reveal(Selection(sender).Single()); }
        catch (Exception) { Notify("无法定位原图，请检查接收文件夹"); }
    }
}
