using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;

namespace LocalSendShelf.UI;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _initial;
    private readonly Func<LocalSendDirectoryProbeResult> _detect;
    private readonly Action<AppSettings, string> _save;
    private string? _path;
    private string? _authorizedDirectory;
    private bool _automatic;
    private bool _confirmed;

    internal SettingsWindow(AppSettings settings, string? currentDirectory,
        Func<LocalSendDirectoryProbeResult> detect, Action<AppSettings, string> save,
        IWindowIntegrationService integration)
    {
        _initial = settings;
        _detect = detect;
        _save = save;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        SourceInitialized += (_, _) => WindowTheme.Attach(this, integration);
        _automatic = string.IsNullOrWhiteSpace(settings.WatchDirectory);
        var probe = detect();
        _path = currentDirectory ?? (_automatic ? probe.DetectedPath : settings.WatchDirectory);
        ShowDirectory(probe);
        PopupSwitch.IsChecked = settings.AutoPopupOnArrival;
        FullscreenSwitch.IsChecked = settings.SuppressPopupInFullscreen;
        StartupSwitch.IsChecked = settings.LaunchAtStartup;
        TimeoutSlider.Value = settings.AutoHideSeconds;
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
    }

    private void ShowDirectory(LocalSendDirectoryProbeResult probe)
    {
        PathLabel.Text = _path ?? "尚未选择接收文件夹";
        SourceLabel.Text = !probe.DirectoryExists || string.IsNullOrWhiteSpace(probe.DetectedPath)
            ? "未能自动探测，请手动选择 LocalSend 接收文件夹。"
            : _automatic && string.Equals(_path, probe.DetectedPath, StringComparison.OrdinalIgnoreCase)
                ? $"自动探测 · {probe.SourceDescription}"
                : $"自动探测结果 · {probe.DetectedPath}";
        ErrorLabel.Text = Directory.Exists(_path) ? "" : "接收目录不存在或无法访问";
    }

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 LocalSend 接收文件夹" };
        if (Directory.Exists(_path)) dialog.InitialDirectory = _path;
        if (dialog.ShowDialog(this) != true) return;
        _automatic = false;
        _path = dialog.FolderName;
        ResetRecycleAuthorizationIfDirectoryChanged();
        ShowDirectory(_detect());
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
        ShowDirectory(probe);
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

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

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

    internal static bool IsSystemDownloadsDirectory(string? path)
    {
        string? normalized = NormalizeDir(path);
        if (string.IsNullOrWhiteSpace(normalized)) return false;

        string? knownDownloads = TryGetKnownDownloadsDirectory();
        if (!string.IsNullOrWhiteSpace(knownDownloads)
            && string.Equals(normalized, NormalizeDir(knownDownloads), StringComparison.OrdinalIgnoreCase))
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

    private static string? TryGetKnownDownloadsDirectory()
    {
        nint pathPtr = 0;
        try
        {
            int hr = SHGetKnownFolderPath(FolderIdDownloads, 0, 0, out pathPtr);
            return hr == 0 && pathPtr != 0 ? Marshal.PtrToStringUni(pathPtr) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (pathPtr != 0) Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(
        in Guid rfid,
        uint dwFlags,
        nint hToken,
        out nint ppszPath);

    private void RecycleClick(object sender, RoutedEventArgs e)
    {
        _confirmed = false;
        if (RecycleSwitch.IsChecked != true) return;
        RecycleSwitch.IsChecked = false;
        if (string.IsNullOrWhiteSpace(_path))
        {
            ErrorLabel.Text = "请先选择接收文件夹，再开启定时清理";
            return;
        }

        ConfirmPathText.Text = FormatDisplayPath(_path);
        ConfirmDownloadsWarning.Visibility = IsSystemDownloadsDirectory(_path)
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
            ErrorLabel.Text = "请选择可访问的接收文件夹";
            return;
        }

        bool enabled = _confirmed && RecycleSwitch.IsChecked == true;
        string? authorizedDir = enabled ? NormalizeDir(_path) : null;
        var dismissDuration = DismissDurations.Children.OfType<RadioButton>().First(r => r.IsChecked == true);
        var duration = Durations.Children.OfType<RadioButton>().First(r => r.IsChecked == true);
        var settings = _initial with
        {
            WatchDirectory = _automatic ? null : _path,
            AutoPopupOnArrival = PopupSwitch.IsChecked == true,
            SuppressPopupInFullscreen = FullscreenSwitch.IsChecked == true,
            AutoHideSeconds = (int)TimeoutSlider.Value,
            LaunchAtStartup = StartupSwitch.IsChecked == true,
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
            ErrorLabel.Text = "保存失败，请检查目录和系统权限后重试";
        }
    }
}
