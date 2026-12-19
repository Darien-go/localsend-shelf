using System.Collections;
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
    private Point _origin;
    private PhotoViewModel[]? _candidate;
    private bool _allowClickToCopy;
    internal bool IsPinned => KeepOpen.IsChecked == true;

    internal ShelfWindow(ShelfShellCoordinator shell, IWindowIntegrationService integration, IEnumerable rows)
    {
        _shell = shell;
        _integration = integration;
        InitializeComponent();
        Rows.ItemsSource = rows;
        _toastTimer.Tick += (_, _) =>
        {
            Toast.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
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
        Show();
        _integration.ShowNoActivate(_handle);
        if (SystemParameters.ClientAreaAnimation)
        {
            var offset = new TranslateTransform();
            PanelRoot.RenderTransform = offset;
            offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0,
                TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        _pressed = IsAnyMouseButtonDown();
        _idle.Start();
    }

    internal void Collapse()
    {
        if (!IsVisible) return;
        _idle.Stop();
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
        CancelCandidate();
        _integration.HideWindow(_handle);
        Hide();
    }

    internal void Refresh(int count, string? directory, int timeoutSeconds, string policySummary)
    {
        _timeoutSeconds = timeoutSeconds;
        CountLabel.Text = count.ToString();
        Empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = directory == null ? "尚未设置接收目录" : "暂无新照片";
        EmptySubtext.Text = directory == null
            ? "点击设置选择你的 LocalSend 接收文件夹"
            : "用手机 LocalSend 传一张照片试试吧";
        PathLabel.Text = directory == null ? "未监听目录" : $"监听：{directory}";
        PathLabel.ToolTip = directory;
        PolicyLabel.Text = policySummary;
        FolderButton.IsEnabled = directory != null;
        HeaderFolderButton.IsEnabled = directory != null;
    }

    internal void Notify(string message)
    {
        _lastActive = Environment.TickCount64;
        ToastText.Text = message;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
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
        bool insideWindow = pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        if (insideWindow) return false;

        // Only exclude clicks that land directly on the Windows taskbar itself (works even with a monitor below!).
        nint taskbar = FindWindowW("Shell_TrayWnd", null);
        if (taskbar != 0 && GetWindowRect(taskbar, out var tbRect))
        {
            bool onTaskbar = pt.X >= tbRect.Left && pt.X <= tbRect.Right && pt.Y >= tbRect.Top && pt.Y <= tbRect.Bottom;
            if (onTaskbar) return false;
        }
        return true;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string lpClassName, string? lpWindowName);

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

    // Batch drag-all handle (drag only)
    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        if (_dragging) return;
        _origin = e.GetPosition(this);
        _candidate = Selection(sender);
        _allowClickToCopy = false;
        if (!CaptureMouse()) _candidate = null;
        e.Handled = true;
    }

    // Photo card surface: short click = copy immediately, hold + move = drag out (just like LocalSendHelper!)
    private void BeginCardInteraction(object sender, MouseButtonEventArgs e)
    {
        if (_dragging) return;
        _origin = e.GetPosition(this);
        _candidate = Selection(sender);
        _allowClickToCopy = _candidate.Length == 1;
        if (!CaptureMouse())
        {
            _candidate = null;
            _allowClickToCopy = false;
        }
        e.Handled = true;
    }

    private void CancelCandidate()
    {
        _candidate = null;
        _allowClickToCopy = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private async void OnPointerUp(object sender, MouseButtonEventArgs e)
    {
        var clickPhoto = _allowClickToCopy && _candidate is [var single] ? single : null;
        CancelCandidate();
        if (clickPhoto != null && !_dragging)
            await Run(() => _shell.Copy(clickPhoto), "复制失败，请稍后重试");
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (e.OriginalSource == this)
        {
            _candidate = null;
            _allowClickToCopy = false;
        }
        base.OnLostMouseCapture(e);
    }

    private async void OnPointerMove(object sender, MouseEventArgs e)
    {
        if (_candidate == null || _dragging) return;
        if (e.LeftButton != MouseButtonState.Pressed) { CancelCandidate(); return; }
        Vector delta = e.GetPosition(this) - _origin;
        if (Math.Abs(delta.X) < Math.Max(6, SystemParameters.MinimumHorizontalDragDistance) &&
            Math.Abs(delta.Y) < Math.Max(6, SystemParameters.MinimumVerticalDragDistance)) return;

        var photos = _candidate;
        _candidate = null;
        _allowClickToCopy = false;
        _dragging = true;
        try
        {
            var task = _shell.PrepareDrag(photos);
            if (await Task.WhenAny(task, Task.Delay(180)) != task) Notify("正在准备兼容图片，请保持按住…");
            var (paths, missingCount) = await task;
            if (!IsVisible) return;
            if (paths.Length == 0)
            {
                Notify("原图已不在接收文件夹，无法拖出");
                return;
            }
            if (!IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed)
            {
                Notify("图片已就绪，请再次拖动");
                return;
            }
            ReleaseMouseCapture();
            if (missingCount > 0)
                Notify($"有 {missingCount} 张原图已不在原位置，已拖出其余 {paths.Length} 张");
            else
                Toast.Visibility = Visibility.Collapsed;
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
