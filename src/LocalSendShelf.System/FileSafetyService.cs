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

    // IFileOperation flags: strictly recycle on delete, never silently permanently delete.
    private const uint FofSilent = 0x00000004;
    private const uint FofNoConfirmation = 0x00000010;
    private const uint FofAllowUndo = 0x00000040;
    private const uint FofNoErrorUi = 0x00000400;
    private const uint FofWantNukeWarning = 0x00004000;
    private const uint FofxEarlyFailure = 0x00100000;
    private const uint FofxRecycleOnDelete = 0x00080000;

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    public Task<bool> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<bool>(ct);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(MoveToRecycleBinCore(filePath));
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("移入回收站失败：{0}", ex.Message);
                tcs.TrySetResult(false);
            }
        })
        {
            IsBackground = true,
            Name = "LocalSendShelf RecycleBin STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static bool MoveToRecycleBinCore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(['\0', '*', '?']) >= 0 ||
            !Path.IsPathFullyQualified(filePath))
            return false;

        var path = Path.GetFullPath(filePath);
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || path.AsSpan(2).Contains(':') ||
            new DriveInfo(root).DriveType != DriveType.Fixed || !File.Exists(path))
            return false;

        // Refuse reparse points / symbolic links on file or parent directory chain.
        var fileInfo = new FileInfo(path);
        if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) || HasReparsePointAncestor(fileInfo.Directory))
            return false;

        var bin = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
        if (SHQueryRecycleBinW(root, ref bin) != 0)
            return false;

        object? fileOpObj = null;
        IShellItem? shellItem = null;
        try
        {
            var comType = Type.GetTypeFromCLSID(ClsidFileOperation);
            if (comType == null) return false;
            fileOpObj = Activator.CreateInstance(comType);
            if (fileOpObj is not IFileOperation fileOp) return false;

            uint flags = FofAllowUndo | FofSilent | FofNoConfirmation | FofNoErrorUi
                       | FofWantNukeWarning | FofxEarlyFailure | FofxRecycleOnDelete;
            if (fileOp.SetOperationFlags(flags) != 0)
                return false;

            Guid iid = IidIShellItem;
            if (SHCreateItemFromParsingName(path, 0, ref iid, out shellItem) != 0 || shellItem == null)
                return false;

            if (fileOp.DeleteItem(shellItem, 0) != 0)
                return false;

            int hr = fileOp.PerformOperations();
            if (hr != 0)
                return false;

            if (fileOp.GetAnyOperationsAborted(out bool aborted) != 0 || aborted)
                return false;

            return !File.Exists(path);
        }
        finally
        {
            if (shellItem != null) Marshal.ReleaseComObject(shellItem);
            if (fileOpObj != null) Marshal.ReleaseComObject(fileOpObj);
        }
    }

    public async Task<int> RunAutoRecycleSweepAsync(
        IEnumerable<ShelfItem> trackedItems, AppSettings settings, CancellationToken ct = default)
    {
        if (!settings.EnableAutoRecycleOriginals || !settings.AutoRecycleConfirmedByUser ||
            settings.AutoRecycleAfterHours <= 0)
            return 0;

        ct.ThrowIfCancellationRequested();

        // Directory-bound authorization: strictly require an explicit authorized directory
        // so auto-detect fallback (e.g. Downloads) or switching folders can never silently recycle files.
        string? rawAuthorized = !string.IsNullOrWhiteSpace(settings.AutoRecycleAuthorizedDirectory)
            ? settings.AutoRecycleAuthorizedDirectory
            : settings.WatchDirectory;
        if (string.IsNullOrWhiteSpace(rawAuthorized))
            return 0;

        string authorizedDir = NormalizeDirectory(rawAuthorized);
        if (!Directory.Exists(authorizedDir) || HasReparsePointAncestor(new DirectoryInfo(authorizedDir)))
            return 0;

        var now = DateTimeOffset.UtcNow;
        int count = 0;

        foreach (var group in trackedItems.GroupBy(item => item.OriginalPath, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (group.Any(item => item.IsPinned || (now - item.ArrivedAt).TotalHours < settings.AutoRecycleAfterHours))
                continue;

            var latest = group.OrderByDescending(i => i.ArrivedAt).First();
            string fullPath;
            try { fullPath = Path.GetFullPath(latest.OriginalPath); }
            catch { continue; }

            string? parent = Path.GetDirectoryName(fullPath);
            if (parent == null || !string.Equals(NormalizeDirectory(parent), authorizedDir, StringComparison.OrdinalIgnoreCase))
                continue;

            // Re-verify file identity before recycling so a same-name replacement or edited file is never touched.
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            if (latest.FileSizeBytes > 0 && info.Length != latest.FileSizeBytes)
                continue;
            if (info.LastWriteTimeUtc > latest.ArrivedAt.UtcDateTime.AddMinutes(2))
                continue;

            if (await MoveToRecycleBinAsync(fullPath, ct).ConfigureAwait(false))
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

    private static string NormalizeDirectory(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool HasReparsePointAncestor(DirectoryInfo? directory)
    {
        for (var current = directory; current != null; current = current.Parent)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;
        }
        return false;
    }

    private static void StartExplorer(string path, bool select)
    {
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var start = new ProcessStartInfo(explorer) { UseShellExecute = false };
        if (select) start.ArgumentList.Add("/select,");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start);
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
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(nint pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(nint popd);
        [PreserveSig] int SetProperties(nint pproparray);
        [PreserveSig] int SetOwnerWindow(nint hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, nint pfopsItem);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, nint pfopsItem);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, nint pfopsItem);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, nint pfopsItem);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, nint pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}
