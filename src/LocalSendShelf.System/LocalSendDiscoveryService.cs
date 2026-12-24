using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;

namespace LocalSendShelf.System;

public sealed class LocalSendDiscoveryService : ILocalSendDiscoveryService
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public string GetSystemDownloadsDirectory()
        => ResolveSystemDownloadsDirectory(TryGetKnownDownloadsFolderNative);

    public LocalSendDirectoryProbeResult DetectReceiveDirectory()
        => DetectReceiveDirectory(Candidates(), GetSystemDownloadsDirectory);

    internal static LocalSendDirectoryProbeResult DetectReceiveDirectory(
        IEnumerable<(string File, string Source)> candidates,
        Func<string> downloadsDirectoryProvider)
    {
        foreach (var (file, source) in candidates)
        {
            var destination = ReadDestination(file);
            if (Path.IsPathFullyQualified(destination ?? "") && Directory.Exists(destination))
            {
                string fileName = Path.GetFileName(file);
                string description = UiStrings.T($"{source}（{fileName}）", $"{source} ({fileName})");
                return new(destination, description, true);
            }
        }

        var downloads = downloadsDirectoryProvider();
        bool exists = Directory.Exists(downloads);
        string fallbackDescription = exists
            ? UiStrings.T("未找到有效的 LocalSend 配置，使用系统下载目录", "No valid LocalSend config found; using system Downloads folder")
            : UiStrings.T("未找到有效的 LocalSend 配置，系统下载目录不存在或无法访问", "No valid LocalSend config found; system Downloads folder is missing or inaccessible");
        return new(downloads, fallbackDescription, exists);
    }

    internal static string ResolveSystemDownloadsDirectory(Func<(int Hr, string? Path)> knownFolderResolver)
    {
        try
        {
            var (hr, knownPath) = knownFolderResolver();
            if (hr == 0 && !string.IsNullOrWhiteSpace(knownPath) && Path.IsPathFullyQualified(knownPath))
                return knownPath;
        }
        catch (Exception ex) when (IsProbeFailure(ex))
        {
            // Fall back to UserProfile\Downloads below.
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    private static (int Hr, string? Path) TryGetKnownDownloadsFolderNative()
    {
        Guid folderId = FolderIdDownloads;
        nint pPath = 0;
        try
        {
            int hr = SHGetKnownFolderPath(ref folderId, 0, 0, out pPath);
            if (hr != 0 || pPath == 0)
                return (hr, null);
            return (0, Marshal.PtrToStringUni(pPath));
        }
        finally
        {
            if (pPath != 0)
                Marshal.FreeCoTaskMem(pPath);
        }
    }

    internal static string? ReadDestination(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            using var json = JsonDocument.Parse(stream); // UTF-8, with or without a BOM.
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("flutter.ls_destination", out var value) &&
                value.ValueKind == JsonValueKind.String)
                return value.GetString()?.Trim();
        }
        catch (Exception ex) when (IsProbeFailure(ex) || ex is JsonException)
        {
            // The next installation may still have a readable configuration.
        }
        return null;
    }

    internal static IEnumerable<(string File, string Source)> EnumerateMsixCandidates(string? localAppDataPath)
    {
        if (string.IsNullOrWhiteSpace(localAppDataPath))
            yield break;

        string packagesRoot = Path.Combine(localAppDataPath, "Packages");
        if (!Directory.Exists(packagesRoot) || IsReparsePoint(packagesRoot))
            yield break;

        var packageDirs = TryRead(() => Directory.GetDirectories(packagesRoot, "*LocalSend*", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }));

        if (packageDirs == null)
            yield break;

        string source = UiStrings.T("Microsoft Store 版 LocalSend 配置", "Microsoft Store LocalSend settings");
        foreach (var packageDir in packageDirs)
        {
            if (IsReparsePoint(packageDir))
                continue;

            string localCache = Path.Combine(packageDir, "LocalCache");
            if (Directory.Exists(localCache) && IsReparsePoint(localCache))
                continue;

            string roaming = Path.Combine(localCache, "Roaming");
            if (Directory.Exists(roaming) && IsReparsePoint(roaming))
                continue;

            yield return (Path.Combine(roaming, "org.localsend", "localsend_app", "shared_preferences.json"), source);
            yield return (Path.Combine(roaming, "LocalSend", "LocalSend", "settings.json"), source);
        }
    }

    private static IEnumerable<(string File, string Source)> Candidates()
    {
        var processes = TryRead(() => Process.GetProcessesByName("localsend_app")) ?? [];
        try
        {
            string runningSource = UiStrings.T("运行中的 LocalSend", "Running LocalSend");
            foreach (var process in processes)
            {
                var directory = TryRead(() => Path.GetDirectoryName(process.MainModule?.FileName));
                if (!string.IsNullOrEmpty(directory))
                    yield return (Path.Combine(directory, "settings.json"), runningSource);
            }
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }

        string shortcutSource = UiStrings.T("开始菜单 LocalSend 快捷方式", "Start Menu LocalSend shortcut");
        foreach (var folder in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
        {
            var root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root)) continue;
            var shortcuts = TryRead(() => Directory.GetFiles(root, "LocalSend.lnk", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }));
            foreach (var shortcut in shortcuts ?? [])
            {
                var directory = TryRead(() => ResolveShortcut(shortcut));
                if (!string.IsNullOrEmpty(directory))
                    yield return (Path.Combine(directory, "settings.json"), shortcutSource);
            }
        }

        string registrySource = UiStrings.T("注册表 LocalSend 安装目录", "Registry LocalSend install folder");
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var location in TryRead(() => InstallLocations(hive, view)) ?? [])
                yield return (Path.Combine(location, "settings.json"), registrySource);
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
        {
            string userConfigSource = UiStrings.T("LocalSend 用户配置", "LocalSend user settings");
            yield return (Path.Combine(appData, "org.localsend", "localsend_app", "shared_preferences.json"), userConfigSource);
            yield return (Path.Combine(appData, "LocalSend", "LocalSend", "settings.json"), userConfigSource);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var msixCandidate in EnumerateMsixCandidates(localAppData))
            yield return msixCandidate;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (IsProbeFailure(ex))
        {
            return true;
        }
    }

    private static string? ResolveShortcut(string path)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return null;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            try { return Path.GetDirectoryName((string)link.TargetPath); }
            finally { Marshal.ReleaseComObject(link); }
        }
        finally { Marshal.ReleaseComObject(shell); }
    }

    private static List<string> InstallLocations(RegistryHive hive, RegistryView view)
    {
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        var locations = new List<string>();
        if (uninstall == null) return locations;
        foreach (var name in uninstall.GetSubKeyNames())
        {
            using var key = TryRead(() => uninstall.OpenSubKey(name));
            if (key == null) continue;
            var displayName = TryRead(() => key.GetValue("DisplayName") as string);
            if (!(displayName ?? name).StartsWith("LocalSend", StringComparison.OrdinalIgnoreCase)) continue;
            var location = TryRead(() => key.GetValue("InstallLocation") as string)?.Trim('"');
            if (!string.IsNullOrEmpty(location) && Path.IsPathFullyQualified(location))
                locations.Add(location);
        }
        return locations;
    }

    private static T? TryRead<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception ex) when (IsProbeFailure(ex)) { return null; }
    }

    private static bool IsProbeFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or NotSupportedException or Win32Exception or COMException or global::System.Security.SecurityException
            or global::System.Reflection.TargetInvocationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(
        ref Guid rfid,
        uint dwFlags,
        nint hToken,
        out nint ppszPath);
}
