using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Wpf = System.Windows;

namespace LocalSendShelf.System;

public sealed class FileSafetyService : IFileSafetyService
{
    private readonly Func<ProcessStartInfo, bool> _defaultAppLauncher;

    public FileSafetyService() : this(null) { }

    internal FileSafetyService(Func<ProcessStartInfo, bool>? defaultAppLauncher)
    {
        _defaultAppLauncher = defaultAppLauncher ?? DefaultStartProcess;
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string BitBucketVolumeKeyPrefix = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
    private const uint CoinitApartmentThreaded = 0x2;
    private const uint CoinitDisableOle1Dde = 0x4;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int EFail = unchecked((int)0x80004005);

    // IFileOperation flags: strictly recycle on delete, never show nuke-warning UI, never permanently delete.
    private const uint FofSilent = 0x00000004;
    private const uint FofNoConfirmation = 0x00000010;
    private const uint FofAllowUndo = 0x00000040;
    private const uint FofNoErrorUi = 0x00000400;
    private const uint FofxEarlyFailure = 0x00100000;
    private const uint FofxRecycleOnDelete = 0x00080000;

    internal const uint RecycleOperationFlags =
        FofAllowUndo | FofSilent | FofNoConfirmation | FofNoErrorUi | FofxEarlyFailure | FofxRecycleOnDelete;

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IidIShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    public string? CaptureFileIdentity(string filePath)
        => NormalizePath(filePath) is { } path ? ReadSnapshot(path)?.Identity : null;

    public async Task<string?> TryExtractShellPreviewAsync(
        string filePath,
        string cacheRootDirectory,
        int maxPixelSize = 256,
        CancellationToken ct = default)
    {
        ShellPreviewResult? result = await TryExtractShellPreviewWithKindAsync(
            filePath, cacheRootDirectory, maxPixelSize, ct).ConfigureAwait(false);
        return result?.PreviewPath;
    }

    public Task<ShellPreviewResult?> TryExtractShellPreviewWithKindAsync(
        string filePath,
        string cacheRootDirectory,
        int maxPixelSize = 256,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested ||
            string.IsNullOrWhiteSpace(filePath) ||
            string.IsNullOrWhiteSpace(cacheRootDirectory))
            return Task.FromResult<ShellPreviewResult?>(null);

        string? fullPath = NormalizePath(filePath);
        if (fullPath == null)
            return Task.FromResult<ShellPreviewResult?>(null);

        int clampedSize = Math.Clamp(maxPixelSize, 32, 1024);
        string thumbCachePath;
        string iconCachePath;
        try
        {
            if (!File.Exists(fullPath))
                return Task.FromResult<ShellPreviewResult?>(null);

            var info = new FileInfo(fullPath);
            thumbCachePath = BuildShellPreviewCachePath(
                fullPath, info.Length, info.LastWriteTimeUtc.Ticks, cacheRootDirectory, clampedSize, ShellPreviewKind.Thumbnail);
            iconCachePath = BuildShellPreviewCachePath(
                fullPath, info.Length, info.LastWriteTimeUtc.Ticks, cacheRootDirectory, clampedSize, ShellPreviewKind.Icon);

            if (TryReadCachedShellPreview(thumbCachePath, iconCachePath) is { } cached)
                return Task.FromResult<ShellPreviewResult?>(cached);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("准备 Shell 缩略图缓存失败：{0}", ex.Message);
            return Task.FromResult<ShellPreviewResult?>(null);
        }

        var tcs = new TaskCompletionSource<ShellPreviewResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            int hrCo = CoInitializeEx(0, CoinitApartmentThreaded | CoinitDisableOle1Dde);
            bool uninitialize = hrCo == 0 || hrCo == SFalse;
            try
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                ShellPreviewResult? result = ExtractShellPreviewOnCurrentSta(
                    fullPath, thumbCachePath, iconCachePath, clampedSize, ct);
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("提取 Shell 缩略图失败：{0}", ex.Message);
                tcs.TrySetResult(null);
            }
            finally
            {
                if (uninitialize)
                    CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "LocalSendShelf ShellPreview STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public Task<FileMediaMetadata?> TryExtractMediaMetadataAsync(
        string filePath,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(filePath))
            return Task.FromResult<FileMediaMetadata?>(null);

        string? fullPath = NormalizePath(filePath);
        if (fullPath == null)
            return Task.FromResult<FileMediaMetadata?>(null);

        string ext = Path.GetExtension(fullPath);
        bool isVideo = AppConstants.IsVideoExtension(ext);
        bool isPdf = !isVideo && AppConstants.IsPdfExtension(ext);
        if (!isVideo && !isPdf)
            return Task.FromResult<FileMediaMetadata?>(null);

        if (!IsRegularExistingFile(fullPath))
            return Task.FromResult<FileMediaMetadata?>(null);

        if (isPdf)
            return Task.Run(() => MediaMetadataProbe.TryProbePdfMetadata(fullPath, ct), CancellationToken.None);

        var tcs = new TaskCompletionSource<FileMediaMetadata?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            int hrCo = CoInitializeEx(0, CoinitApartmentThreaded | CoinitDisableOle1Dde);
            bool uninitialize = hrCo == 0 || hrCo == SFalse;
            try
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                FileMediaMetadata? result = MediaMetadataProbe.TryProbeVideoMetadataOnCurrentSta(fullPath, ct);
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("提取视频元数据失败：{0}", ex.Message);
                tcs.TrySetResult(null);
            }
            finally
            {
                if (uninitialize)
                    CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "LocalSendShelf MediaMetadata STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public bool OpenWithDefaultApp(string filePath)
        => OpenWithDefaultAppCore(filePath, _defaultAppLauncher);

    internal static bool OpenWithDefaultAppCore(string filePath, Func<ProcessStartInfo, bool> launcher)
    {
        ArgumentNullException.ThrowIfNull(launcher);

        try
        {
            if (!AppConstants.IsSafeToOpenWithDefaultApp(filePath))
                return false;

            string? fullPath = NormalizePath(filePath);
            if (fullPath == null ||
                Path.GetPathRoot(fullPath) is not { Length: 3 } root ||
                !char.IsLetter(root[0]) ||
                root[1] != ':' ||
                root[2] != '\\')
                return false;

            if (!AppConstants.IsSafeToOpenWithDefaultApp(fullPath))
                return false;

            if (Path.GetDirectoryName(fullPath) is not { } parentDir || !IsSafeDirectory(parentDir))
                return false;

            if (!IsRegularExistingFile(fullPath))
                return false;

            var startInfo = new ProcessStartInfo
            {
                FileName = fullPath,
                UseShellExecute = true,
                ErrorDialog = false
            };

            return launcher(startInfo);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("安全打开默认应用失败：{0}", ex.Message);
            return false;
        }
    }

    internal static bool IsRegularExistingFile(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
                return false;

            FileAttributes attrs = File.GetAttributes(fullPath);
            return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static bool DefaultStartProcess(ProcessStartInfo startInfo)
    {
        using Process? process = Process.Start(startInfo);
        return true;
    }

    internal static string BuildShellPreviewCachePath(
        string fullPath,
        long fileSizeBytes,
        long lastWriteUtcTicks,
        string cacheRootDirectory,
        int maxPixelSize,
        ShellPreviewKind kind = ShellPreviewKind.Icon)
    {
        int clampedSize = Math.Clamp(maxPixelSize, 32, 1024);
        string key = $"v2|{fullPath.ToUpperInvariant()}|{fileSizeBytes}|{lastWriteUtcTicks}|{clampedSize}";
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string hash = Convert.ToHexString(hashBytes, 0, 16).ToLowerInvariant();
        string suffix = kind switch
        {
            ShellPreviewKind.Thumbnail => "_thumb.png",
            ShellPreviewKind.Icon => "_icon.png",
            _ => ".png"
        };
        return Path.Combine(cacheRootDirectory, "shell-icons", $"{hash}{suffix}");
    }

    private static ShellPreviewResult? TryReadCachedShellPreview(string thumbCachePath, string iconCachePath)
    {
        if (File.Exists(thumbCachePath) && new FileInfo(thumbCachePath).Length > 0)
            return new ShellPreviewResult(thumbCachePath, ShellPreviewKind.Thumbnail);

        if (File.Exists(iconCachePath) && new FileInfo(iconCachePath).Length > 0)
            return new ShellPreviewResult(iconCachePath, ShellPreviewKind.Icon);

        return null;
    }

    private static ShellPreviewResult? ExtractShellPreviewOnCurrentSta(
        string fullPath,
        string thumbCachePath,
        string iconCachePath,
        int pixelSize,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return null;

        if (TryReadCachedShellPreview(thumbCachePath, iconCachePath) is { } cached)
            return cached;

        IShellItemImageFactory? factory = null;
        nint hBitmap = 0;
        try
        {
            Guid iid = IidIShellItemImageFactory;
            int hr = SHCreateItemFromParsingName(fullPath, 0, ref iid, out factory);
            if (hr != 0 || factory == null || ct.IsCancellationRequested)
                return null;

            var nativeSize = new NativeSize { Width = pixelSize, Height = pixelSize };
            ShellPreviewKind kind;
            string cachePath;

            hr = factory.GetImage(nativeSize, Siigbf.ResizeToFit | Siigbf.ThumbnailOnly, out hBitmap);
            if (hr == 0 && hBitmap != 0)
            {
                kind = ShellPreviewKind.Thumbnail;
                cachePath = thumbCachePath;
            }
            else
            {
                if (hBitmap != 0)
                {
                    DeleteObject(hBitmap);
                    hBitmap = 0;
                }

                if (ct.IsCancellationRequested)
                    return null;

                hr = factory.GetImage(nativeSize, Siigbf.ResizeToFit | Siigbf.IconOnly, out hBitmap);
                if (hr != 0 || hBitmap == 0)
                    return null;

                kind = ShellPreviewKind.Icon;
                cachePath = iconCachePath;
            }

            if (ct.IsCancellationRequested)
                return null;

            BitmapSource bitmap = ConvertHBitmapToBitmapSource(hBitmap);

            byte[] pngBytes;
            using (var memoryStream = new MemoryStream())
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(memoryStream);
                pngBytes = memoryStream.ToArray();
            }

            if (pngBytes.Length == 0 || ct.IsCancellationRequested)
                return null;

            string? cacheDir = Path.GetDirectoryName(cachePath);
            if (string.IsNullOrEmpty(cacheDir))
                return null;

            Directory.CreateDirectory(cacheDir);
            string tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tempPath, pngBytes);
                File.Move(tempPath, cachePath, overwrite: true);
                return new ShellPreviewResult(cachePath, kind);
            }
            catch (IOException) when (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
            {
                return new ShellPreviewResult(cachePath, kind);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        finally
        {
            if (hBitmap != 0)
                DeleteObject(hBitmap);
            if (factory != null)
                Marshal.FinalReleaseComObject(factory);
        }
    }

    internal static BitmapSource ConvertHBitmapToBitmapSource(nint hBitmap)
    {
        if (hBitmap != 0 &&
            GetObjectW(hBitmap, Marshal.SizeOf<NativeBitmap>(), out NativeBitmap bm) > 0 &&
            bm.Width > 0 &&
            bm.Height != 0 &&
            bm.BitsPixel == 32)
        {
            int width = bm.Width;
            int height = Math.Abs(bm.Height);
            nint hdc = GetDC(0);
            if (hdc != 0)
            {
                try
                {
                    var bmi = new BitmapInfo
                    {
                        Header = new BitmapInfoHeader
                        {
                            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                            Width = width,
                            Height = -height, // Top-Down DIB
                            Planes = 1,
                            BitCount = 32,
                            Compression = BiRgb
                        }
                    };

                    byte[] bgraPixels = new byte[checked(width * height * 4)];
                    int scanLines = GetDIBits(hdc, hBitmap, 0, (uint)height, bgraPixels, ref bmi, DibRgbColors);
                    if (scanLines > 0)
                        return CreateBitmapSourceFrom32bppDib(width, height, bgraPixels);
                }
                finally
                {
                    _ = ReleaseDC(0, hdc);
                }
            }
        }

        BitmapSource fallback = Imaging.CreateBitmapSourceFromHBitmap(
            hBitmap,
            nint.Zero,
            Wpf.Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());
        fallback.Freeze();
        return fallback;
    }

    internal static BitmapSource CreateBitmapSourceFrom32bppDib(int width, int height, byte[] bgraPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(bgraPixels);

        int stride = checked(width * 4);
        int requiredBytes = checked(stride * height);
        if (bgraPixels.Length < requiredBytes)
            throw new ArgumentException("BGRA 像素缓冲区长度不足。", nameof(bgraPixels));

        bool hasNonZeroAlpha = false;
        for (int i = 3; i < requiredBytes; i += 4)
        {
            if (bgraPixels[i] != 0)
            {
                hasNonZeroAlpha = true;
                break;
            }
        }

        PixelFormat format = hasNonZeroAlpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32;
        BitmapSource source = BitmapSource.Create(
            width,
            height,
            96,
            96,
            format,
            null,
            bgraPixels,
            stride);
        source.Freeze();
        return source;
    }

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

        if (IsVolumeNukeOnDeleteEnabled(root))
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

            if (fileOp.SetOperationFlags(RecycleOperationFlags) != 0)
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

    internal static string? TryExtractVolumeGuid(string? volumeName)
    {
        if (string.IsNullOrWhiteSpace(volumeName))
            return null;

        int openBrace = volumeName.IndexOf('{');
        int closeBrace = openBrace >= 0 ? volumeName.IndexOf('}', openBrace + 1) : -1;
        if (openBrace < 0 || closeBrace <= openBrace + 1)
            return null;

        string candidate = volumeName.Substring(openBrace, closeBrace - openBrace + 1);
        return Guid.TryParse(candidate, out _) ? candidate : null;
    }

    internal static string? TryGetVolumeGuid(string volumeRoot)
    {
        if (string.IsNullOrWhiteSpace(volumeRoot))
            return null;

        string mountPoint = volumeRoot.EndsWith('\\') ? volumeRoot : volumeRoot + "\\";
        var buffer = new char[128];
        if (!GetVolumeNameForVolumeMountPointW(mountPoint, buffer, (uint)buffer.Length))
            return null;

        int nullIndex = Array.IndexOf(buffer, '\0');
        string volumeName = nullIndex >= 0 ? new string(buffer, 0, nullIndex) : new string(buffer);
        return TryExtractVolumeGuid(volumeName);
    }

    internal static bool IsVolumeNukeOnDeleteEnabled(
        string volumeRoot,
        Func<string, string?>? volumeGuidResolver = null,
        Func<string, object?>? registryValueReader = null)
    {
        try
        {
            string? guid = (volumeGuidResolver ?? TryGetVolumeGuid)(volumeRoot);
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            object? rawValue = registryValueReader != null
                ? registryValueReader(guid)
                : ReadBitBucketNukeOnDeleteValue(guid);

            return rawValue switch
            {
                int i => i == 1,
                uint u => u == 1,
                long l => l == 1,
                _ => false
            };
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("读取卷回收站 NukeOnDelete 配置失败：{0}", ex.Message);
            return false;
        }
    }

    private static object? ReadBitBucketNukeOnDeleteValue(string volumeGuid)
    {
        using var key = Registry.CurrentUser.OpenSubKey(BitBucketVolumeKeyPrefix + volumeGuid);
        return key?.GetValue("NukeOnDelete");
    }

    public async Task<int> RunAutoRecycleSweepAsync(
        IEnumerable<ShelfItem> trackedItems, AppSettings settings, CancellationToken ct = default)
    {
        if (!settings.EnableAutoRecycleOriginals || !settings.AutoRecycleConfirmedByUser ||
            settings.AutoRecycleAfterHours <= 0)
            return 0;

        ct.ThrowIfCancellationRequested();

        // Directory-bound authorization: strictly require an explicit local authorized directory
        // so auto-detect fallback (e.g. Downloads) or switching folders can never silently recycle files.
        if (NormalizePath(settings.AutoRecycleAuthorizedDirectory) is not { } directory ||
            Path.GetPathRoot(directory) is not { Length: 3 } ||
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
    {
        // Validate path synchronously so callers get immediate FileNotFoundException for invalid/missing targets,
        // then dispatch cross-process Shell RPC onto a dedicated background STA thread so the UI thread never stalls.
        string fullPath = ResolveExistingFilePath(filePath);
        _ = DispatchRevealResolvedPathAsync(fullPath, OpenFolderAndSelectItemOnCurrentSta, StartExplorerSelectFallback);
    }

    public void OpenFolder(string directoryPath)
    {
        if (Directory.Exists(directoryPath))
            StartExplorerOpenFolder(Path.GetFullPath(directoryPath));
    }

    internal static Task DispatchRevealInExplorerAsync(
        string filePath,
        Func<string, int> shellOpenAndSelect,
        Action<string> fallbackStartExplorer)
    {
        string fullPath = ResolveExistingFilePath(filePath);
        return DispatchRevealResolvedPathAsync(fullPath, shellOpenAndSelect, fallbackStartExplorer);
    }

    private static Task DispatchRevealResolvedPathAsync(
        string fullPath,
        Func<string, int> shellOpenAndSelect,
        Action<string> fallbackStartExplorer)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            int hr = CoInitializeEx(0, CoinitApartmentThreaded | CoinitDisableOle1Dde);
            bool uninitialize = hr == 0 || hr == SFalse;
            try
            {
                RevealResolvedPathCore(fullPath, shellOpenAndSelect, fallbackStartExplorer);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("后台定位资源管理器文件失败：{0}", ex.Message);
            }
            finally
            {
                if (uninitialize)
                    CoUninitialize();
                completion.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "LocalSendShelf RevealInExplorer STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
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
        RevealResolvedPathCore(fullPath, shellOpenAndSelect, fallbackStartExplorer);
    }

    internal static void RevealResolvedPathCore(
        string fullPath,
        Func<string, int> shellOpenAndSelect,
        Action<string> fallbackStartExplorer)
    {
        if (NormalizePath(fullPath) is { } shellPath)
        {
            try
            {
                if (shellOpenAndSelect(shellPath) == 0)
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
            if (!TryCreatePidlOnCurrentSta(fullPath, out nint pidl))
                return false;

            try
            {
                return true;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pidl);
            }
        });
    }

    internal static int OpenFolderAndSelectItemNative(string fullPath)
        => RunInStaCom(() => OpenFolderAndSelectItemOnCurrentSta(fullPath));

    private static int OpenFolderAndSelectItemOnCurrentSta(string fullPath)
    {
        if (!TryCreatePidlOnCurrentSta(fullPath, out nint pidl))
            return EFail;

        try
        {
            return SHOpenFolderAndSelectItems(pidl, 0, 0, 0);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static bool TryCreatePidlOnCurrentSta(string fullPath, out nint pidl)
    {
        pidl = 0;
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        if (SHParseDisplayName(fullPath, 0, out pidl, 0, out _) == 0 && pidl != 0)
            return true;

        pidl = 0;
        if (TryCreatePidlViaShellItem(fullPath, out pidl))
            return true;

        if (fullPath.Length >= 260 &&
            fullPath.Length >= 3 &&
            char.IsLetter(fullPath[0]) &&
            fullPath[1] == ':' &&
            !fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            string extended = @"\\?\" + fullPath;
            if (SHParseDisplayName(extended, 0, out pidl, 0, out _) == 0 && pidl != 0)
                return true;
            pidl = 0;
            if (TryCreatePidlViaShellItem(extended, out pidl))
                return true;
        }

        return false;
    }

    private static bool TryCreatePidlViaShellItem(string parsingPath, out nint pidl)
    {
        pidl = 0;
        IShellItem? item = null;
        try
        {
            Guid iid = IidIShellItem;
            if (SHCreateItemFromParsingName(parsingPath, 0, ref iid, out item) != 0 || item == null)
                return false;

            return SHGetIDListFromObject(item, out pidl) == 0 && pidl != 0;
        }
        finally
        {
            if (item != null)
                Marshal.ReleaseComObject(item);
        }
    }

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

    internal static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.IndexOfAny(['\0', '*', '?']) >= 0)
            return null;

        bool isDrivePath = path.Length >= 3 &&
            char.IsLetter(path[0]) &&
            path[1] == ':' &&
            (path[2] == '\\' || path[2] == '/') &&
            !path.AsSpan(2).Contains(':');

        bool isUncPath = path.Length > 2 &&
            path.StartsWith(@"\\", StringComparison.Ordinal) &&
            path[2] is not ('\\' or '?' or '.') &&
            !path.Contains(':');

        if (!isDrivePath && !isUncPath)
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

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint,
        [Out] char[] lpszVolumeName,
        uint cchBufferLength);

    private const uint BiRgb = 0;
    private const uint DibRgbColors = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBitmap
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetObjectW(nint hObject, int cbBuffer, out NativeBitmap lpvObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDIBits(
        nint hdc,
        nint hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BitmapInfo lpbmi,
        uint usage);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [Flags]
    private enum Siigbf : uint
    {
        ResizeToFit = 0x00000000,
        BiggerSizeOk = 0x00000001,
        MemoryOnly = 0x00000002,
        IconOnly = 0x00000004,
        ThumbnailOnly = 0x00000008,
        InCacheOnly = 0x00000010,
        CropToSquare = 0x00000020,
        WideThumbnails = 0x00000040,
        IconBackground = 0x00000080,
        ScaleUp = 0x00000100
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string root, ref RecycleBinInfo info);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        nint pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName,
        nint pbc,
        out nint ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetIDListFromObject(
        [MarshalAs(UnmanagedType.IUnknown)] object punk,
        out nint ppidl);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(
        nint pidlFolder,
        uint cidl,
        nint apidl,
        uint dwFlags);

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, Siigbf flags, out nint phbm);
    }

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
