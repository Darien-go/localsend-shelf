using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;

namespace LocalSendShelf.UI;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _initial;
    private readonly Func<LocalSendDirectoryProbeResult> _detect;
    private readonly Func<string> _getSystemDownloadsDirectory;
    private readonly Action<AppSettings, string> _save;
    private string? _path;
    private string? _authorizedDirectory;
    private bool _automatic;
    private bool _confirmed;

    internal SettingsWindow(
        AppSettings settings,
        string? currentDirectory,
        Func<LocalSendDirectoryProbeResult> detect,
        Func<string> getSystemDownloadsDirectory,
        Action<AppSettings, string> save,
        IWindowIntegrationService integration)
    {
        _initial = settings;
        _detect = detect;
        _getSystemDownloadsDirectory = getSystemDownloadsDirectory;
        _save = save;
        InitializeComponent();
        WindowTheme.ApplyLanguageFont(this);
        MaxHeight = SystemParameters.WorkArea.Height;
        SourceInitialized += (_, _) => WindowTheme.Attach(this, integration, isMainShelf: false);
        _automatic = string.IsNullOrWhiteSpace(settings.WatchDirectory);
        var probe = detect();
        _path = currentDirectory ?? (_automatic ? probe.DetectedPath : settings.WatchDirectory);

        PopupSwitch.IsChecked = settings.AutoPopupOnArrival;
        FullscreenSwitch.IsChecked = settings.SuppressPopupInFullscreen;
        IncludeNonImageSwitch.IsChecked = settings.IncludeNonImageFiles;
        GroupLivePhotosSwitch.IsChecked = settings.GroupLivePhotos;
        StartupSwitch.IsChecked = settings.LaunchAtStartup;
        TimeoutSlider.Value = settings.AutoHideSeconds;

        string normalizedLang = UiStrings.NormalizeLanguageSetting(settings.UiLanguage);
        LanguageComboBox.SelectedItem = LanguageComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, normalizedLang, StringComparison.OrdinalIgnoreCase))
            ?? LanguageComboBox.Items.OfType<ComboBoxItem>().First();

        DismissSwitch.IsChecked = settings.EnableAutoDismissFromShelf;
        var dismissOptions = DismissDurations.Children.OfType<RadioButton>();
        (dismissOptions.FirstOrDefault(r => (string)r.Tag == settings.AutoDismissAfterMinutes.ToString())
            ?? dismissOptions.ElementAt(2)).IsChecked = true;
        _confirmed = settings.EnableAutoRecycleOriginals
            && settings.AutoRecycleConfirmedByUser
            && !string.IsNullOrWhiteSpace(settings.AutoRecycleAuthorizedDirectory)
            && string.Equals(
                NormalizeDir(settings.AutoRecycleAuthorizedDirectory),
                NormalizeDir(_path),
                StringComparison.OrdinalIgnoreCase);
        _authorizedDirectory = _confirmed ? NormalizeDir(settings.AutoRecycleAuthorizedDirectory) : null;
        RecycleSwitch.IsChecked = _confirmed;
        var options = Durations.Children.OfType<RadioButton>();
        (options.FirstOrDefault(r => (string)r.Tag == settings.AutoRecycleAfterHours.ToString())
            ?? options.ElementAt(1)).IsChecked = true;

        ApplyLocalization();
        ShowDirectory(probe, showValidationError: false);
    }

    private void ApplyLocalization()
    {
        WindowTheme.ApplyLanguageFont(this);
        Title = UiStrings.T("LocalSend Shelf · 设置", "LocalSend Shelf · Settings");

        DirectoryEyebrow.Text = UiStrings.T("接收目录", "Receive folder");
        PopupEyebrow.Text = UiStrings.T("弹出与收起", "Popup & auto-hide");
        GeneralEyebrow.Text = UiStrings.T("启动与语言", "Startup & language");
        DismissEyebrow.Text = UiStrings.T("面板整理", "Shelf organization");
        RecycleEyebrow.Text = UiStrings.T("原文件清理", "Original file cleanup");

        DirectorySectionTitle.Text = UiStrings.T("LocalSend 接收目录", "LocalSend receive folder");
        BrowseButton.Content = UiStrings.T("选择文件夹", "Choose folder");
        DetectButton.Content = UiStrings.T("重新自动探测", "Re-detect");

        PopupSwitch.Content = UiStrings.T("收到新文件时自动滑出", "Auto-show shelf on new arrivals");
        FullscreenSwitch.Content = UiStrings.T("全屏看视频 / 演示 / 游戏时免打扰", "Do not disturb during fullscreen apps");
        IncludeNonImageSwitch.Content = UiStrings.T(
            "同时接管视频、PDF 等其他文件（支持直拖）",
            "Also show videos, PDFs & other files (drag-ready)");
        GroupLivePhotosTitle.Text = UiStrings.T(
            "自动折叠实况照片 (Live Photo)",
            "Group iPhone Live Photos");
        GroupLivePhotosDesc.Text = UiStrings.T(
            "同名前缀的 .HEIC 与短 .MOV 合并为一张 LIVE 卡片",
            "Merge paired .HEIC and short .MOV files into one LIVE card");
        AutomationProperties.SetName(GroupLivePhotosSwitch, GroupLivePhotosTitle.Text);
        TimeoutLabel.Text = UiStrings.T("鼠标离开后自动收起", "Auto-hide after pointer leaves");
        AutomationProperties.SetName(TimeoutSlider, UiStrings.T("自动收起秒数", "Auto-hide delay in seconds"));
        UpdateTimeoutValueLabel();

        StartupSwitch.Content = UiStrings.T("开机自动启动", "Launch at Windows startup");
        LanguageLabel.Text = UiStrings.T("界面语言", "Language");
        LanguageAutoItem.Content = UiStrings.T("跟随系统", "System default");

        DismissBadgeText.Text = UiStrings.T("安全 · 不删原文件", "Safe · Keeps files");
        DismissSwitchTitle.Text = UiStrings.T("定时从面板移出（仅隐藏）", "Auto-dismiss from shelf (hide only)");
        AutomationProperties.SetName(DismissSwitch, DismissSwitchTitle.Text);
        DismissDetailText.Text = UiStrings.T(
            "到点后只从本软件面板里隐藏，不会删除或移动电脑里的原文件；重启电脑后会保留未过期的项目，已钉住的项目不会被移出。",
            "Hides expired items from the shelf without deleting or moving files on disk. Pinned items are always kept.");
        DismissDurationHeading.Text = UiStrings.T("面板保留显示时长", "Keep visible on shelf for");
        DismissOpt30.Content = UiStrings.T("30 分钟", "30 min");
        DismissOpt120.Content = UiStrings.T("2 小时", "2 hr");
        DismissOpt360.Content = UiStrings.T("6 小时", "6 hr");
        DismissOpt1440.Content = UiStrings.T("24 小时", "24 hr");

        RecycleBadgeText.Text = UiStrings.T("移入回收站", "Recycle Bin");
        RecycleSwitchTitle.Text = UiStrings.T("定时清理临时原文件", "Auto-recycle old received files");
        AutomationProperties.SetName(RecycleSwitch, RecycleSwitchTitle.Text);
        WarningText.Text = UiStrings.T(
            "开启后将自动把超时的已接收原文件移入 Windows 回收站（可随时恢复），已钉住的项目不会被清理。",
            "Moves expired received files to the Windows Recycle Bin (recoverable). Pinned items are never recycled.");
        RecycleDurationHeading.Text = UiStrings.T("原文件保留时长", "Keep original files for");
        RecycleOpt12.Content = UiStrings.T("12 小时", "12 hr");
        RecycleOpt24.Content = UiStrings.T("24 小时", "24 hr");
        RecycleOpt72.Content = UiStrings.T("72 小时", "72 hr");
        RecycleOpt168.Content = UiStrings.T("7 天", "7 days");

        CancelButton.Content = UiStrings.T("取消", "Cancel");
        SaveButton.Content = UiStrings.T("保存", "Save");

        AutomationProperties.SetName(Confirmation, UiStrings.T("确认开启定时清理", "Confirm auto-recycle"));
        ConfirmTitleText.Text = UiStrings.T("确认开启原文件定时清理？", "Enable scheduled file recycling?");
        ConfirmLeadText.Text = UiStrings.T(
            "将授权定时清理以下目录中通过 LocalSend 接收的超时文件：",
            "This authorizes moving expired LocalSend files to Recycle Bin inside:");
        ConfirmDownloadsWarningText.Text = UiStrings.T(
            "注意：当前为系统默认「下载」目录，强烈建议先为 LocalSend 指定单独的接收文件夹再开启自动回收。",
            "Warning: This is your default Windows Downloads folder. Choose a dedicated LocalSend folder before enabling auto-recycle.");
        ConfirmFooterNote.Text = UiStrings.T(
            "保存设置后生效；仅移入 Windows 回收站，不会直接永久删除。",
            "Takes effect after saving. Files are moved to the Windows Recycle Bin, never permanently deleted.");
        Decline.Content = UiStrings.T("取消", "Cancel");
        ConfirmEnableButtonText.Text = UiStrings.T("确认开启", "Enable");
        AutomationProperties.SetName(ConfirmEnableButton, ConfirmEnableButtonText.Text);
    }

    private void SetStatusMessage(string message, bool isError)
    {
        ErrorLabel.Text = message;
        ErrorLabel.SetResourceReference(
            TextBlock.ForegroundProperty,
            isError ? "Danger" : "Muted");
    }

    private void UpdateTimeoutValueLabel()
    {
        if (TimeoutValueLabel == null) return;
        int seconds = (int)Math.Round(TimeoutSlider.Value);
        TimeoutValueLabel.Text = UiStrings.T($"{seconds} 秒", $"{seconds} s");
    }

    private void TimeoutSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        => UpdateTimeoutValueLabel();

    private void ShowDirectory(LocalSendDirectoryProbeResult probe, bool showValidationError = false)
    {
        PathLabel.Text = _path ?? UiStrings.T("尚未选择接收文件夹", "No receive folder selected");
        SourceLabel.Text = !probe.DirectoryExists || string.IsNullOrWhiteSpace(probe.DetectedPath)
            ? UiStrings.T("未能自动探测，请手动选择 LocalSend 接收文件夹。", "Could not auto-detect. Please choose your LocalSend receive folder.")
            : _automatic && string.Equals(_path, probe.DetectedPath, StringComparison.OrdinalIgnoreCase)
                ? UiStrings.T($"自动探测 · {probe.SourceDescription}", $"Auto-detected · {probe.SourceDescription}")
                : UiStrings.T($"自动探测结果 · {probe.DetectedPath}", $"Detected path · {probe.DetectedPath}");

        if (Directory.Exists(_path))
        {
            SetStatusMessage(string.Empty, isError: false);
        }
        else if (showValidationError)
        {
            SetStatusMessage(
                UiStrings.T("接收目录不存在或无法访问", "Receive folder does not exist or is inaccessible"),
                isError: true);
        }
        else
        {
            SetStatusMessage(
                UiStrings.T("请选择可访问的接收文件夹", "Choose an accessible receive folder"),
                isError: false);
        }
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = UiStrings.T("选择 LocalSend 接收文件夹", "Choose LocalSend Receive Folder") };
        if (Directory.Exists(_path)) dialog.InitialDirectory = _path;
        if (dialog.ShowDialog(this) != true) return;
        _automatic = false;
        _path = dialog.FolderName;
        ResetRecycleAuthorizationIfDirectoryChanged();
        ShowDirectory(_detect(), showValidationError: false);
    }

    private void DetectClick(object sender, RoutedEventArgs e)
    {
        var probe = _detect();
        if (probe.DirectoryExists && !string.IsNullOrWhiteSpace(probe.DetectedPath))
        {
            _automatic = true;
            _path = probe.DetectedPath;
            ResetRecycleAuthorizationIfDirectoryChanged();
        }
        ShowDirectory(probe, showValidationError: false);
    }

    private void ResetRecycleAuthorizationIfDirectoryChanged()
    {
        if (_confirmed && !string.Equals(NormalizeDir(_path), _authorizedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _confirmed = false;
            _authorizedDirectory = null;
            RecycleSwitch.IsChecked = false;
        }
    }

    private static string? NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return path; }
    }

    private static string FormatDisplayPath(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return full;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path;
        }
    }

    internal static bool IsSystemDownloadsDirectory(string? path, string? knownDownloadsDirectory)
    {
        string? normalized = NormalizeDir(path);
        if (string.IsNullOrWhiteSpace(normalized)) return false;

        if (!string.IsNullOrWhiteSpace(knownDownloadsDirectory)
            && string.Equals(normalized, NormalizeDir(knownDownloadsDirectory), StringComparison.OrdinalIgnoreCase))
            return true;

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string defaultDownloads = Path.Combine(userProfile, "Downloads");
            if (string.Equals(normalized, NormalizeDir(defaultDownloads), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private string? TryGetSystemDownloadsDirectory()
    {
        try { return _getSystemDownloadsDirectory(); }
        catch { return null; }
    }

    private void RecycleClick(object sender, RoutedEventArgs e)
    {
        _confirmed = false;
        if (RecycleSwitch.IsChecked != true) return;
        RecycleSwitch.IsChecked = false;
        if (string.IsNullOrWhiteSpace(_path))
        {
            SetStatusMessage(
                UiStrings.T("请先选择接收文件夹，再开启定时清理", "Choose a receive folder before enabling auto-recycle"),
                isError: true);
            return;
        }

        ConfirmPathText.Text = FormatDisplayPath(_path);
        ConfirmDownloadsWarning.Visibility = IsSystemDownloadsDirectory(_path, TryGetSystemDownloadsDirectory())
            ? Visibility.Visible
            : Visibility.Collapsed;
        Confirmation.Visibility = Visibility.Visible;
        Form.IsEnabled = false;
        Decline.Focus();
    }

    private void FinishConfirmation(bool accepted)
    {
        _confirmed = accepted;
        _authorizedDirectory = accepted ? NormalizeDir(_path) : null;
        RecycleSwitch.IsChecked = accepted;
        Confirmation.Visibility = Visibility.Collapsed;
        Form.IsEnabled = true;
        RecycleSwitch.Focus();
    }

    private void ConfirmClick(object sender, RoutedEventArgs e) => FinishConfirmation(true);
    private void DeclineClick(object sender, RoutedEventArgs e) => FinishConfirmation(false);
    private void CancelClick(object sender, RoutedEventArgs e) => Close();

    private void OnKeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (Confirmation.IsVisible) FinishConfirmation(false);
        else Close();
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_path))
        {
            SetStatusMessage(
                UiStrings.T("请选择可访问的接收文件夹", "Please choose an accessible receive folder"),
                isError: true);
            return;
        }

        bool enabled = _confirmed && RecycleSwitch.IsChecked == true;
        string? authorizedDir = enabled ? NormalizeDir(_path) : null;
        var dismissDuration = DismissDurations.Children.OfType<RadioButton>().First(r => r.IsChecked == true);
        var duration = Durations.Children.OfType<RadioButton>().First(r => r.IsChecked == true);
        string selectedLanguage = (LanguageComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? UiStrings.Auto;
        var settings = _initial with
        {
            WatchDirectory = _automatic ? null : _path,
            AutoPopupOnArrival = PopupSwitch.IsChecked == true,
            SuppressPopupInFullscreen = FullscreenSwitch.IsChecked == true,
            IncludeNonImageFiles = IncludeNonImageSwitch.IsChecked == true,
            GroupLivePhotos = GroupLivePhotosSwitch.IsChecked == true,
            AutoHideSeconds = (int)TimeoutSlider.Value,
            LaunchAtStartup = StartupSwitch.IsChecked == true,
            UiLanguage = UiStrings.NormalizeLanguageSetting(selectedLanguage),
            EnableAutoDismissFromShelf = DismissSwitch.IsChecked == true,
            AutoDismissAfterMinutes = int.Parse((string)dismissDuration.Tag),
            EnableAutoRecycleOriginals = enabled,
            AutoRecycleConfirmedByUser = enabled,
            AutoRecycleAuthorizedDirectory = authorizedDir,
            AutoRecycleAfterHours = int.Parse((string)duration.Tag)
        };
        try
        {
            _save(settings, _path);
            Close();
        }
        catch (Exception)
        {
            SetStatusMessage(
                UiStrings.T("保存失败，请检查目录和系统权限后重试", "Save failed. Please check folder and system permissions."),
                isError: true);
        }
    }
}
