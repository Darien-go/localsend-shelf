using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LocalSendShelf.System;

public sealed class FileSafetyService : IFileSafetyService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const uint CoinitApartmentThreaded = 0x2;
    private const uint CoinitDisableOle1Dde = 0x4;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int EFail = unchecked((int)0x80004005);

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

    public string? CaptureFileIdentity(string filePath)
        => NormalizePath(filePath) is { } path ? ReadSnapshot(path)?.Identity : null;

    public Task<bool> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default)
        => RecycleAsync(filePath, null, ct);

    internal sealed record AutoRecycleRequest(string Directory, ShelfItem Item);

    private static Task<bool> RecycleAsync(string filePath, AutoRecycleRequest? request, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<bool>(ct);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                bool recycled = MoveToRecycleBinCore(filePath, request, ct);
                if (!recycled) ct.ThrowIfCancellationRequested();
                tcs.TrySetResult(recycled);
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

    private static bool MoveToRecycleBinCore(string filePath, AutoRecycleRequest? request, CancellationToken ct)
    {
        var path = NormalizePath(filePath);
        if (path == null || Path.GetPathRoot(path) is not { Length: 3 } root ||
            new DriveInfo(root).DriveType != DriveType.Fixed)
            return false;

        var sink = RecycleProgressSink.Prepare(path, request, ct);
        if (sink == null)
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

            if (fileOp.Advise(sink, out uint cookie) != 0)
                return false;

            try
            {
                return fileOp.DeleteItem(shellItem, 0) == 0 &&
                       fileOp.PerformOperations() == 0 &&
                       fileOp.GetAnyOperationsAborted(out bool aborted) == 0 && !aborted &&
                       sink.Recycled;
            }
            finally
            {
                fileOp.Unadvise(cookie);
            }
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
        if (NormalizePath(settings.AutoRecycleAuthorizedDirectory) is not { } directory ||
            !IsSafeDirectory(directory))
            return 0;

        var authorizedDir = Path.TrimEndingDirectorySeparator(directory);
        var now = DateTimeOffset.UtcNow;
        int count = 0;

        foreach (var group in trackedItems.GroupBy(item => NormalizePath(item.OriginalPath), StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            // Every record for this path must identify the same original, including older entries.
            var original = group.First();
            if (group.Key is not { } path ||
                !string.Equals(Path.GetDirectoryName(path), authorizedDir, StringComparison.OrdinalIgnoreCase) ||
                RecordedSnapshot(original) is not { } expected ||
                group.Any(item => item.IsPinned || (now - item.ArrivedAt).TotalHours < settings.AutoRecycleAfterHours ||
                                  RecordedSnapshot(item) != expected))
                continue;

            if (await RecycleAsync(path, new AutoRecycleRequest(authorizedDir, original), ct).ConfigureAwait(false))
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
        => RevealInExplorerCore(filePath, OpenFolderAndSelectItemNative, StartExplorerSelectFallback);

    public void OpenFolder(string directoryPath)
    {
        if (Directory.Exists(directoryPath))
            StartExplorerOpenFolder(Path.GetFullPath(directoryPath));
    }

    internal static string ResolveExistingFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOfAny(['"', '\0', '\r', '\n']) >= 0)
            throw new FileNotFoundException("找不到要定位的文件。", filePath);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FileNotFoundException("找不到要定位的文件。", filePath, ex);
        }

        if (!File.Exists(fullPath))
            throw new FileNotFoundException("找不到要定位的文件。", fullPath);

        return fullPath;
    }

    internal static void RevealInExplorerCore(
        string filePath,
        Func<string, int> shellOpenAndSelect,
        Action<string> fallbackStartExplorer)
    {
        string fullPath = ResolveExistingFilePath(filePath);
        if (NormalizePath(fullPath) is { } localPath)
        {
            try
            {
                if (shellOpenAndSelect(localPath) == 0)
                    return;
            }
            catch (Exception ex) when (ex is COMException or ExternalException)
            {
                Trace.TraceWarning("Shell 定位文件失败，降级到 explorer.exe：{0}", ex.Message);
            }
        }

        fallbackStartExplorer(fullPath);
    }

    internal static string BuildExplorerSelectArguments(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            throw new ArgumentException("文件路径不能为空。", nameof(fullPath));
        if (fullPath.IndexOfAny(['"', '\0', '\r', '\n']) >= 0)
            throw new ArgumentException("文件路径包含非法引号或控制字符。", nameof(fullPath));

        string normalized = Path.GetFullPath(fullPath);
        if (normalized.IndexOfAny(['"', '\0', '\r', '\n']) >= 0)
            throw new ArgumentException("文件路径包含非法引号或控制字符。", nameof(fullPath));

        return $"/select,\"{normalized}\"";
    }

    internal static ProcessStartInfo CreateExplorerSelectStartInfo(string fullPath)
    {
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        return new ProcessStartInfo(explorer)
        {
            Arguments = BuildExplorerSelectArguments(fullPath),
            UseShellExecute = false
        };
    }

    internal static bool TryResolvePidl(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        return RunInStaCom(() =>
        {
            nint pidl = ILCreateFromPathW(fullPath);
            if (pidl == 0)
                return false;

            try
            {
                return true;
            }
            finally
            {
                ILFree(pidl);
            }
        });
    }

    internal static int OpenFolderAndSelectItemNative(string fullPath)
        => RunInStaCom(() =>
        {
            nint pidl = ILCreateFromPathW(fullPath);
            if (pidl == 0)
                return EFail;

            try
            {
                return SHOpenFolderAndSelectItems(pidl, 0, 0, 0);
            }
            finally
            {
                ILFree(pidl);
            }
        });

    private static T RunInStaCom<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            int hr = CoInitializeEx(0, CoinitApartmentThreaded | CoinitDisableOle1Dde);
            if (hr == 0 || hr == SFalse)
            {
                try
                {
                    return action();
                }
                finally
                {
                    CoUninitialize();
                }
            }

            if (hr != RpcEChangedMode)
                return action();
        }

        T result = default!;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            int hr = CoInitializeEx(0, CoinitApartmentThreaded | CoinitDisableOle1Dde);
            bool uninitialize = hr == 0 || hr == SFalse;
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                if (uninitialize)
                    CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "LocalSendShelf Shell STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
            global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();

        return result;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(['\0', '*', '?']) >= 0 || path.AsSpan(2).Contains(':') ||
            path[1] != ':')
            return null;

        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static bool IsSafeDirectory(string path)
    {
        for (var current = new DirectoryInfo(path); current != null; current = current.Parent)
        {
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
        }
        return true;
    }

    private readonly record struct FileSnapshot(string Identity, long Length, long WriteTicks);

    private static FileSnapshot? RecordedSnapshot(ShelfItem item)
    {
        if (string.IsNullOrWhiteSpace(item.FileIdentityKey) || item.FileSizeBytes <= 0 || item.FileLastWriteUtcTicks <= 0)
            return null;

        return new FileSnapshot(item.FileIdentityKey, item.FileSizeBytes, item.FileLastWriteUtcTicks);
    }

    // Read identity, size and timestamp from the same handle so they cannot describe different files.
    private static FileSnapshot? ReadSnapshot(string path)
    {
        if (Path.GetDirectoryName(path) is not { } parent || !IsSafeDirectory(parent))
            return null;

        const uint GenericRead = 0x80000000;
        const uint FileFlagOpenReparsePoint = 0x00200000;
        using var handle = CreateFileW(path, GenericRead, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, FileFlagOpenReparsePoint, 0);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return null;

        var identity = $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}:{info.FileIndexLow:X8}";
        long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        long writeTime = ((long)info.LastWriteHigh << 32) | info.LastWriteLow;
        if (writeTime < 0 || writeTime > DateTime.MaxValue.ToFileTimeUtc())
            return null;
        return new FileSnapshot(identity, length, DateTime.FromFileTimeUtc(writeTime).Ticks);
    }

    private static FileSnapshot? ValidateTarget(string path, AutoRecycleRequest? request)
    {
        if (request == null) return ReadSnapshot(path);
        if (!string.Equals(Path.GetDirectoryName(path), request.Directory, StringComparison.OrdinalIgnoreCase) ||
            RecordedSnapshot(request.Item) is not { } expected)
            return null;

        return ReadSnapshot(path) == expected ? expected : null;
    }

    private static void StartExplorerSelectFallback(string fullPath)
    {
        using var process = Process.Start(CreateExplorerSelectStartInfo(fullPath));
    }

    private static void StartExplorerOpenFolder(string directoryPath)
    {
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var start = new ProcessStartInfo(explorer) { UseShellExecute = false };
        start.ArgumentList.Add(directoryPath);
        using var process = Process.Start(start);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public FileAttributes Attributes;
        public uint CreationLow, CreationHigh;
        public uint LastAccessLow, LastAccessHigh;
        public uint LastWriteLow, LastWriteHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share,
        nint security, FileMode disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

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

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern void ILFree(nint pidl);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(
        nint pidlFolder,
        uint cidl,
        nint apidl,
        uint dwFlags);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComVisible(true)]
    [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int hr, nint created);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint destination, nint name);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint destination, nint name, int hr, nint created);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint destination, nint name);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint destination, nint name, int hr, nint created);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint flags, nint destination, nint name);
        [PreserveSig] int PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int hr, nint created);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    internal sealed class RecycleProgressSink : IFileOperationProgressSink
    {
        private const uint TsfDeleteRecycleIfPossible = 0x00000080;
        private const uint SigdnFileSystemPath = 0x80058000;
        private const int Abort = unchecked((int)0x80004004);
        private readonly string _path;
        private readonly AutoRecycleRequest? _request;
        private readonly FileSnapshot _initial;
        private readonly CancellationToken _ct;
        private bool _approved;
        public bool Recycled { get; private set; }

        private RecycleProgressSink(string path, AutoRecycleRequest? request, FileSnapshot initial, CancellationToken ct)
        {
            _path = path;
            _request = request;
            _initial = initial;
            _ct = ct;
        }

        internal static RecycleProgressSink? Prepare(string path, AutoRecycleRequest? request, CancellationToken ct)
            => ValidateTarget(path, request) is { } initial ? new(path, request, initial, ct) : null;

        public int PreDeleteItem(uint dwFlags, IShellItem psiItem)
        {
            _approved = false;
            try
            {
                if (_ct.IsCancellationRequested || (dwFlags & TsfDeleteRecycleIfPossible) == 0 ||
                    psiItem.GetDisplayName(SigdnFileSystemPath, out var actual) != 0 ||
                    !string.Equals(actual, _path, StringComparison.OrdinalIgnoreCase) ||
                    ValidateTarget(actual, _request) != _initial || _ct.IsCancellationRequested)
                    return Abort;

                _approved = true;
                return 0;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("回收前核验失败：{0}", ex.Message);
                return Abort;
            }
        }

        public int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated)
        {
            Recycled = _approved && hrDelete >= 0 && psiNewlyCreated != null;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, nint item, nint name) => 0;
        public int PostRenameItem(uint flags, nint item, nint name, int hr, nint created) => 0;
        public int PreMoveItem(uint flags, nint item, nint destination, nint name) => 0;
        public int PostMoveItem(uint flags, nint item, nint destination, nint name, int hr, nint created) => 0;
        public int PreCopyItem(uint flags, nint item, nint destination, nint name) => 0;
        public int PostCopyItem(uint flags, nint item, nint destination, nint name, int hr, nint created) => 0;
        public int PreNewItem(uint flags, nint destination, nint name) => 0;
        public int PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int hr, nint created) => 0;
        public int UpdateProgress(uint total, uint completed) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink pfops, out uint pdwCookie);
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
