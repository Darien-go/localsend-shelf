using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;

namespace LocalSendShelf.System;

public sealed class LocalSendDiscoveryService : ILocalSendDiscoveryService
{
    public LocalSendDirectoryProbeResult DetectReceiveDirectory()
    {
        foreach (var (file, source) in Candidates())
        {
            var destination = ReadDestination(file);
            if (Path.IsPathFullyQualified(destination ?? "") && Directory.Exists(destination))
                return new(destination, $"{source}（{Path.GetFileName(file)}）", true);
        }

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        bool exists = Directory.Exists(downloads);
        return new(downloads, exists ? "未找到有效的 LocalSend 配置，使用系统下载目录"
            : "未找到有效的 LocalSend 配置，系统下载目录不存在或无法访问", exists);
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

    private static IEnumerable<(string File, string Source)> Candidates()
    {
        var processes = TryRead(() => Process.GetProcessesByName("localsend_app")) ?? [];
        try
        {
            foreach (var process in processes)
            {
                var directory = TryRead(() => Path.GetDirectoryName(process.MainModule?.FileName));
                if (!string.IsNullOrEmpty(directory))
                    yield return (Path.Combine(directory, "settings.json"), "运行中的 LocalSend");
            }
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }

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
                    yield return (Path.Combine(directory, "settings.json"), "开始菜单 LocalSend 快捷方式");
            }
        }

        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var location in TryRead(() => InstallLocations(hive, view)) ?? [])
                yield return (Path.Combine(location, "settings.json"), "注册表 LocalSend 安装目录");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
        {
            yield return (Path.Combine(appData, "org.localsend", "localsend_app", "shared_preferences.json"), "LocalSend 用户配置");
            yield return (Path.Combine(appData, "LocalSend", "LocalSend", "settings.json"), "LocalSend 用户配置");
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
}
