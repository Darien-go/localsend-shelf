using System.Collections;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.UI;

public partial class ShelfWindow : Window
{
    internal const long OutsideClickGraceMs = 500;
    internal const double DefaultHeight = 516;
    internal const double EmptyHeight = 340;
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;

    private readonly ShelfShellCoordinator _shell;
    private readonly IWindowIntegrationService _integration;
    private readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private nint _handle;
    private int _timeoutSeconds;
    private long _lastActive;
    private long _presentedTick;
    private bool _menuOpen, _dragging, _pressed;
    private bool _repositioning, _repositionScheduled;
    private bool _collapsing, _closing;
    private int _collapseGeneration;
    private int _operations;
    private Point _origin;
    private PhotoViewModel[]? _candidate;
    private bool _allowClickToCopy;
    private bool _hasDirectory = true;

    internal bool IsPinned => KeepOpen.IsChecked == true;
    internal bool IsEffectivelyVisible => IsVisible && !_collapsing;

    internal ShelfWindow(ShelfShellCoordinator shell, IWindowIntegrationService integration, IEnumerable rows)
    {
        _shell = shell;
        _integration = integration;
        InitializeComponent();
        WindowTheme.ApplyLanguageFont(this);
        ApplyLocalization();
        Rows.ItemsSource = rows;
        _toastTimer.Tick += (_, _) =>
        {
            Toast.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };
        _idle.Tick += CheckIdle;
        Closing += (_, _) =>
        {
            _closing = true;
            _collapseGeneration++;
            _collapsing = false;
        };
        Closed += (_, _) => { _idle.Stop(); _toastTimer.Stop(); };
    }

    internal void ApplyLocalization()
    {
        WindowTheme.ApplyLanguageFont(this);
        KeepOpen.ToolTip = UiStrings.T("钉住面板，防止自动收起", "Pin shelf to keep open");
        HeaderFolderButton.ToolTip = UiStrings.T("打开 LocalSend 接收文件夹", "Open LocalSend receive folder");
        HeaderSettingsButton.ToolTip = UiStrings.T("偏好设置", "Settings");
        HeaderHideButton.ToolTip = UiStrings.T("收起面板", "Hide shelf");
        SubtitleLabel.Text = UiStrings.T(
            "单击复制 (Ctrl+V) · 按住直接拖进微信/网页/文档",
            "Click to copy (Ctrl+V) · Drag directly into apps");
        FolderButton.Content = UiStrings.T("打开接收文件夹", "Open receive folder");
        UpdateEmptyButtons(_hasDirectory);
        UpdateFilterBar();
    }

    private void UpdateFilterBar()
    {
        var session = _shell.Session;
        bool show = session.HasMultipleCategories;
        FilterBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        var activeStyle = (Style)FindResource("FilterPillActive");
        var normalStyle = (Style)FindResource("FilterPill");

        void Configure(Button button, ShelfFileCategory category, int count, string label, bool alwaysVisible = false)
        {
            bool visible = alwaysVisible || count > 0 || session.ActiveFilter == category;
            button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            button.Content = $"{label} {count}";
            button.Style = session.ActiveFilter == category ? activeStyle : normalStyle;
        }

        Configure(FilterAllButton, ShelfFileCategory.All, session.TotalCount, UiStrings.T("全部", "All"), alwaysVisible: true);
        Configure(FilterImageButton, ShelfFileCategory.Image, session.ImageCount, UiStrings.T("图片", "Photos"));
        Configure(FilterVideoButton, ShelfFileCategory.Video, session.VideoCount, UiStrings.T("视频", "Videos"));
        Configure(FilterDocumentButton, ShelfFileCategory.Document, session.DocumentCount, UiStrings.T("文档", "Docs"));
        Configure(FilterOtherButton, ShelfFileCategory.Other, session.OtherCount, UiStrings.T("其他", "Other"));
    }

    private void UpdateEmptyButtons(bool hasDirectory)
    {
        _hasDirectory = hasDirectory;
        if (hasDirectory)
        {
            FolderButton.Visibility = Visibility.Visible;
            FolderButton.IsEnabled = true;
            ChangeFolderButton.Content = UiStrings.T("更改目录", "Change folder");
            ChangeFolderButton.Style = (Style)FindResource("Action");
        }
        else
        {
            FolderButton.Visibility = Visibility.Collapsed;
            FolderButton.IsEnabled = false;
            ChangeFolderButton.Content = UiStrings.T("选择接收文件夹", "Choose folder");
            ChangeFolderButton.Style = (Style)FindResource("Primary");
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        _integration.ConfigureShelfWindow(_handle);
        WindowTheme.Attach(this, _integration, isMainShelf: true);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!IsVisible || _handle == 0 || _repositioning) return;
        RepositionAndShowNoActivate();
        ScheduleRepositionAfterLayout();
    }

    internal void Present()
    {
        long now = Environment.TickCount64;
        _lastActive = now;
        _presentedTick = now;

        // Cancel any in-flight fade-out animation so re-opening feels immediate.
        if (_collapsing)
        {
            _collapseGeneration++;
            _collapsing = false;
            ContentHost.BeginAnimation(OpacityProperty, null);
        }
        else if (IsVisible)
        {
            return;
        }

        if (_handle == 0)
            _handle = new WindowInteropHelper(this).EnsureHandle();

        if (!IsVisible)
        {
            (Left, Top) = _integration.ComputeBottomRightAnchor(_handle, Width, Height);
            Show();
        }
        RepositionAndShowNoActivate();
        ScheduleRepositionAfterLayout();

        if (SystemParameters.ClientAreaAnimation)
        {
            ContentHost.BeginAnimation(OpacityProperty, null);
            var offset = new TranslateTransform(0, 8);
            ContentHost.RenderTransform = offset;
            ContentHost.Opacity = 0;

            ContentHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            offset.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
        else
        {
            ContentHost.BeginAnimation(OpacityProperty, null);
            ContentHost.Opacity = 1;
            ContentHost.RenderTransform = Transform.Identity;
        }

        ConsumeMouseEdgeState();
        if (!IsPinned)
            _idle.Start();
        else
            _idle.Stop();
    }

    private void RepositionAndShowNoActivate()
    {
        if (_handle == 0 || _repositioning) return;
        _repositioning = true;
        try
        {
            _integration.PositionBottomRightAndShowNoActivate(_handle, Width, Height);
        }
        finally
        {
            _repositioning = false;
        }
    }

    private void ScheduleRepositionAfterLayout()
    {
        if (_repositionScheduled) return;
        _repositionScheduled = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _repositionScheduled = false;
            if (IsVisible && !_collapsing && _handle != 0)
                RepositionAndShowNoActivate();
        }));
    }

    internal void Collapse(bool immediate = false)
    {
        if (!IsVisible) return;
        _idle.Stop();
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
        CancelCandidate();

        if (immediate || _closing || !SystemParameters.ClientAreaAnimation)
        {
            _collapseGeneration++;
            _collapsing = false;
            FinishHideImmediate();
            return;
        }

        if (_collapsing) return;

        _collapsing = true;
        int generation = ++_collapseGeneration;

        var fadeOut = new DoubleAnimation(ContentHost.Opacity, 0, TimeSpan.FromMilliseconds(90))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (generation != _collapseGeneration)
                return;
            _collapsing = false;
            FinishHideImmediate();
        };
        ContentHost.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void FinishHideImmediate()
    {
        ContentHost.BeginAnimation(OpacityProperty, null);
        ContentHost.Opacity = 1;
        ContentHost.RenderTransform = Transform.Identity;
        if (_handle != 0)
            _integration.HideWindow(_handle);
        if (IsVisible)
            Hide();
    }

    internal void Refresh(int count, string? directory, int timeoutSeconds, string policySummary, string policyTooltip)
    {
        _timeoutSeconds = timeoutSeconds;
        CountLabel.Text = count.ToString();
        Empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = directory == null
            ? UiStrings.T("尚未设置接收目录", "No receive folder set")
            : UiStrings.T("暂无新文件", "No files yet");
        EmptySubtext.Text = directory == null
            ? UiStrings.T("点击下方按钮选择你的 LocalSend 接收文件夹", "Choose your LocalSend receive folder below")
            : UiStrings.T("用手机 LocalSend 传张照片或文件试试吧", "Send a photo or file from LocalSend to see it here");
        PathLabel.Text = directory == null
            ? UiStrings.T("未监听目录", "Not watching")
            : UiStrings.T($"监听：{directory}", $"Watching: {directory}");
        PathLabel.ToolTip = directory;
        PolicyLabel.Text = policySummary;
        PolicyLabel.ToolTip = policyTooltip;
        HeaderFolderButton.IsEnabled = directory != null;
        UpdateEmptyButtons(directory != null);
        UpdateFilterBar();

        double targetHeight = count == 0 ? EmptyHeight : DefaultHeight;
        if (Math.Abs(Height - targetHeight) > 0.5)
        {
            Height = targetHeight;
            if (IsEffectivelyVisible && _handle != 0)
            {
                RepositionAndShowNoActivate();
                ScheduleRepositionAfterLayout();
            }
        }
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
        long now = Environment.TickCount64;
        bool click = PollMouseClick();
        if (IsPinned || _dragging || _menuOpen || _operations > 0 || IsMouseOver || _candidate != null)
        {
            _lastActive = now;
            return;
        }

        // Protect newly presented shelves for 500ms so an in-progress click in another app never immediately dismisses it.
        bool inGraceWindow = now - _presentedTick < OutsideClickGraceMs;

        // A taskbar or tray-overflow click may itself be a tray toggle. Leave that click to the tray service.
        bool clickedOutsideAboveTaskbar = !inGraceWindow && click && IsCursorOutsideAboveTaskbar();
        if (clickedOutsideAboveTaskbar
            || now - _lastActive >= _timeoutSeconds * 1000L)
        {
            if (clickedOutsideAboveTaskbar)
                _shell.RecordAutoCollapseByOutsideClick();
            Collapse();
        }
    }

    private void ConsumeMouseEdgeState()
    {
        short left = GetAsyncKeyState(VkLButton);
        short right = GetAsyncKeyState(VkRButton);
        _pressed = (left & 0x8000) != 0 || (right & 0x8000) != 0;
    }

    private bool PollMouseClick()
    {
        short left = GetAsyncKeyState(VkLButton);
        short right = GetAsyncKeyState(VkRButton);
        return DetectMouseClick(left, right, ref _pressed);
    }

    internal static bool DetectMouseClick(short leftState, short rightState, ref bool wasDown)
    {
        bool isDown = (leftState & 0x8000) != 0 || (rightState & 0x8000) != 0;
        bool activeOrEdge = (leftState & 0x8001) != 0 || (rightState & 0x8001) != 0;
        bool clicked = !wasDown && activeOrEdge;
        wasDown = isDown;
        return clicked;
    }

    private bool IsCursorOutsideAboveTaskbar()
    {
        if (_integration.IsCursorOverTaskbarOrTrayOverflow())
            return false;
        if (_handle == 0 || !GetCursorPos(out var pt) || !GetWindowRect(_handle, out var rect))
            return false;
        bool insideShelf = pt.X >= rect.Left && pt.X < rect.Right && pt.Y >= rect.Top && pt.Y < rect.Bottom;
        return !insideShelf;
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

    private void KeepOpenClick(object sender, RoutedEventArgs e)
    {
        _lastActive = Environment.TickCount64;
        if (IsPinned)
        {
            _idle.Stop();
        }
        else if (IsVisible)
        {
            ConsumeMouseEdgeState();
            _idle.Start();
        }
    }

    private void HideClick(object sender, RoutedEventArgs e) => Collapse();
    private void SettingsClick(object sender, RoutedEventArgs e) => _shell.OpenSettingsDialog();
    private void FolderClick(object sender, RoutedEventArgs e) => _shell.OpenReceiveFolder();

    private static PhotoViewModel[] Selection(object sender) => ((FrameworkElement)sender).DataContext switch
    {
        PhotoViewModel photo => [photo],
        ShelfBatchViewModel batch => batch.VisiblePhotos.ToArray(),
        _ => []
    };

    private void FilterClick(object sender, RoutedEventArgs e)
    {
        _lastActive = Environment.TickCount64;
        if (sender is Button { Tag: string tag } && Enum.TryParse<ShelfFileCategory>(tag, out var category))
            _shell.SetCategoryFilter(category);
    }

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

    // Card surface: short click = copy immediately, hold + move = drag out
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
            await Run(() => _shell.Copy(clickPhoto), UiStrings.T("复制失败，请稍后重试", "Copy failed. Please try again."));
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
            if (await Task.WhenAny(task, Task.Delay(180)) != task)
                Notify(UiStrings.T("正在准备文件，请保持按住…", "Preparing files — keep holding…"));
            var (paths, missingCount, failedCount) = await task;
            if (!IsEffectivelyVisible) return;
            string issue = (missingCount, failedCount) switch
            {
                (0, 0) => "",
                (_, 0) => UiStrings.T($"{missingCount} 项原文件已不在接收文件夹", $"{missingCount} file(s) are no longer in the receive folder"),
                (0, _) => UiStrings.T($"{failedCount} 项文件转换或准备失败", $"{failedCount} file(s) failed to prepare"),
                _ => UiStrings.T($"{missingCount} 项缺失，{failedCount} 项准备失败", $"{missingCount} missing, {failedCount} failed to prepare")
            };
            if (paths.Length == 0)
            {
                Notify(issue.Length == 0
                    ? UiStrings.T("架子内容已变化，请重新选择", "Shelf items changed — please select again")
                    : UiStrings.T($"{issue}，无法拖出", $"{issue} — unable to drag"));
                return;
            }
            if (!IsMouseCaptured || Mouse.LeftButton != MouseButtonState.Pressed)
            {
                Notify(issue.Length == 0
                    ? UiStrings.T("文件已就绪，请再次拖动", "Files ready — drag again")
                    : UiStrings.T($"{issue}，请重新拖动其余文件", $"{issue} — drag again for the rest"));
                return;
            }
            ReleaseMouseCapture();
            if (issue.Length > 0)
                Notify(UiStrings.T($"{issue}，仅拖出其余 {paths.Length} 项", $"{issue} — dragging remaining {paths.Length}"));
            else
                Toast.Visibility = Visibility.Collapsed;
            _shell.StartDrag(paths);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Notify(UiStrings.T("文件准备失败，请检查原文件后重试", "Failed to prepare files. Please try again.")); }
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
        await Run(() => _shell.Copy(Selection(sender).Single()), UiStrings.T("复制失败，请稍后重试", "Copy failed. Please try again."));

    private void PinClick(object sender, RoutedEventArgs e) => _shell.TogglePin(Selection(sender).Single());

    private async void RemoveClick(object sender, RoutedEventArgs e) =>
        await Run(() => _shell.Remove(Selection(sender), false), UiStrings.T("移出失败", "Failed to remove"));

    private async void RecycleClick(object sender, RoutedEventArgs e) =>
        await Run(() => _shell.Remove(Selection(sender), true), UiStrings.T("未能移入回收站，原文件已保留", "Could not move to Recycle Bin — files kept"));

    private void RevealClick(object sender, RoutedEventArgs e)
    {
        try { _shell.Reveal(Selection(sender).Single()); }
        catch (Exception) { Notify(UiStrings.T("无法定位原文件，请检查接收文件夹", "Unable to locate file in Explorer")); }
    }

    private void PreviewClick(object sender, RoutedEventArgs e)
    {
        _lastActive = Environment.TickCount64;
        _shell.OpenItemWithDefaultApp(Selection(sender).Single());
    }

    private async void CopyLiveVideoClick(object sender, RoutedEventArgs e) =>
        await Run(() => _shell.CopyLiveVideo(Selection(sender).Single()),
            UiStrings.T("复制实况视频失败，请稍后重试", "Failed to copy Live Video. Please try again."));

    private void PlayLiveVideoClick(object sender, RoutedEventArgs e)
    {
        _lastActive = Environment.TickCount64;
        var photo = Selection(sender).Single();
        if (!string.IsNullOrWhiteSpace(photo.Item.LivePhotoVideoPath))
            _shell.OpenPathWithDefaultApp(photo.Item.LivePhotoVideoPath);
    }

    private void SplitLivePhotoClick(object sender, RoutedEventArgs e)
    {
        _lastActive = Environment.TickCount64;
        _shell.SplitLivePhoto(Selection(sender).Single());
    }
}
