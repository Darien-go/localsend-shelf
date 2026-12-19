using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;

namespace LocalSendShelf.System;

public sealed class FileSafetyService : IFileSafetyService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004, FofNoConfirmation = 0x0010, FofAllowUndo = 0x0040,
        FofNoErrorUi = 0x0400, FofWantNukeWarning = 0x4000;

    public Task<bool> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(['\0', '*', '?']) >= 0 ||
                !Path.IsPathFullyQualified(filePath)) return false;

            var path = Path.GetFullPath(filePath);
            var root = Path.GetPathRoot(path);
            // FOF_ALLOWUNDO is best-effort. Refuse paths without a local, queryable recycle bin.
            if (root is not { Length: 3 } || path.Length >= 260 || path.AsSpan(2).Contains(':') ||
                new DriveInfo(root).DriveType != DriveType.Fixed || !File.Exists(path)) return false;
            var bin = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
            if (SHQueryRecycleBinW(root, ref bin) != 0) return false;

            var operation = new ShellFileOperation
            {
                Function = FoDelete,
                From = path + "\0\0",
                // Keep the shell's permanent-destruction warning if recycling becomes impossible.
                Flags = FofAllowUndo | FofSilent | FofNoConfirmation | FofNoErrorUi | FofWantNukeWarning
            };
            ct.ThrowIfCancellationRequested();
            return SHFileOperationW(ref operation) == 0 && !operation.Aborted && !File.Exists(path);
        }, ct);

    public async Task<int> RunAutoRecycleSweepAsync(
        IEnumerable<ShelfItem> trackedItems, AppSettings settings, CancellationToken ct = default)
    {
        if (!settings.EnableAutoRecycleOriginals || !settings.AutoRecycleConfirmedByUser ||
            settings.AutoRecycleAfterHours <= 0) return 0;

        ct.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        int count = 0;
        // A later arrival or a pinned record must protect a reused path, even if an older entry expired.
        foreach (var group in trackedItems.GroupBy(item => item.OriginalPath, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Any(item => item.IsPinned || (now - item.ArrivedAt).TotalHours < settings.AutoRecycleAfterHours))
                continue;

            if (await MoveToRecycleBinAsync(group.Key, ct).ConfigureAwait(false))
                count++;
        }
        return count;
    }

    public void SetLaunchAtStartup(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            existing?.DeleteValue(AppConstants.StartupRegistryValueName, throwOnMissingValue: false);
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(AppConstants.StartupRegistryValueName, $"\"{Path.GetFullPath(executablePath)}\"", RegistryValueKind.String);
    }

    public void RevealInExplorer(string filePath)
    {
        if (File.Exists(filePath))
            StartExplorer(Path.GetFullPath(filePath), select: true);
    }

    public void OpenFolder(string directoryPath)
    {
        if (Directory.Exists(directoryPath))
            StartExplorer(Path.GetFullPath(directoryPath), select: false);
    }

    private static void StartExplorer(string path, bool select)
    {
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var start = new ProcessStartInfo(explorer) { UseShellExecute = false };
        if (select) start.ArgumentList.Add("/select,");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileOperation
    {
        public nint Window;
        public uint Function;
        public string From;
        public nint To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public nint NameMappings;
        public nint ProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string root, ref RecycleBinInfo info);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShellFileOperation operation);
}
