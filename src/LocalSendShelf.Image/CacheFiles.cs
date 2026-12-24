using System.IO;

namespace LocalSendShelf.Image;

internal static class CacheFiles
{
    private readonly record struct CacheDirectoryPolicy(
        string Name,
        bool Recursive,
        bool PruneEmptySubdirectories,
        string[] AllowedExtensions);

    private static readonly string[] Directories = ["thumbs", "converted"];

    private static readonly CacheDirectoryPolicy[] PurgePolicies =
    [
        new("thumbs", Recursive: false, PruneEmptySubdirectories: false, [".jpg", ".tmp"]),
        new("converted", Recursive: true, PruneEmptySubdirectories: true, [".jpg", ".tmp"]),
        new("shell-icons", Recursive: true, PruneEmptySubdirectories: true, [".png", ".tmp"]),
    ];

    // Writers run in parallel. A sweep must never see a live temporary file as an orphan.
    private static readonly ReaderWriterLockSlim SweepLock = new();

    public static void EnsureDirectories(string root)
    {
        EnsureDirectory(root);
        foreach (string name in Directories)
            EnsureDirectory(Path.Combine(root, name));
    }

    private static void EnsureDirectory(string path)
    {
        var directory = Directory.CreateDirectory(path);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Cache directory cannot be a link: {path}");
    }

    public static bool TryTouch(string path)
    {
        SweepLock.EnterReadLock();
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length == 0)
                return false;

            try
            {
                // Windows may defer or disable automatic access time updates.
                file.LastAccessTimeUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return File.Exists(path);
            }
            return true;
        }
        finally
        {
            SweepLock.ExitReadLock();
        }
    }

    public static void WriteBytes(byte[] data, string path, CancellationToken ct)
    {
        string parentDir = Path.GetDirectoryName(path)
            ?? throw new IOException($"Cache file path has no parent directory: {path}");
        string temp = Path.Combine(parentDir, $"{Guid.NewGuid():N}.tmp");
        SweepLock.EnterReadLock();
        try
        {
            ct.ThrowIfCancellationRequested();
            EnsureParentDirectorySafe(parentDir);

            if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Cache target cannot be a link: {path}");

            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(data, 0, data.Length);

            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        finally
        {
            SweepLock.ExitReadLock();
        }
    }

    private static void EnsureParentDirectorySafe(string directoryPath)
    {
        var dir = new DirectoryInfo(directoryPath);
        for (var current = dir; current != null; current = current.Parent)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Cache directory cannot be a link: {current.FullName}");
        }

        var created = Directory.CreateDirectory(directoryPath);
        created.Refresh();
        if (created.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Cache directory cannot be a link: {created.FullName}");
    }

    public static void Purge(string root, long maxBytes, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(ttl, TimeSpan.Zero);
        SweepLock.EnterWriteLock();
        try
        {
            if (!IsSafeLocalDirectory(new DirectoryInfo(root)))
                return;

            var now = DateTime.UtcNow;
            var retained = new List<FileInfo>();
            var subdirectoriesToPrune = new List<DirectoryInfo>();
            long total = 0;

            foreach (var policy in PurgePolicies)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var directory = new DirectoryInfo(Path.Combine(root, policy.Name));
                    if (!IsSafeLocalDirectory(directory))
                        continue;

                    ScanDirectory(directory, policy, now, ttl, retained, subdirectoriesToPrune, ref total, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The directory may be unavailable. Still clean the other cache.
                }
            }

            if (total > maxBytes)
            {
                foreach (var file in retained.OrderBy(file => file.LastAccessTimeUtc))
                {
                    ct.ThrowIfCancellationRequested();
                    if (total <= maxBytes)
                        break;
                    if (TryDelete(file.FullName))
                        total -= file.Length;
                }
            }

            // Prune emptied subdirectories (e.g. converted\{hash}) bottom-up after TTL and LRU eviction.
            foreach (var subDir in subdirectoriesToPrune.OrderByDescending(d => d.FullName.Length))
            {
                ct.ThrowIfCancellationRequested();
                TryDeleteEmptyDirectory(subDir);
            }
        }
        finally
        {
            SweepLock.ExitWriteLock();
        }
    }

    private static void ScanDirectory(
        DirectoryInfo rootDir,
        CacheDirectoryPolicy policy,
        DateTime now,
        TimeSpan ttl,
        List<FileInfo> retained,
        List<DirectoryInfo> subdirectoriesToPrune,
        ref long total,
        CancellationToken ct)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootDir);

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();

            try
            {
                foreach (var file in current.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    // Only ever touch Shelf's own generated artifacts.
                    if (!HasAllowedExtension(file.Extension, policy.AllowedExtensions))
                        continue;

                    if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        now - file.LastWriteTimeUtc >= ttl)
                    {
                        if (TryDelete(file.FullName))
                            continue;
                    }
                    else
                    {
                        retained.Add(file);
                    }

                    total += file.Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Continue scanning remaining directories even if one folder is locked/inaccessible.
            }

            if (!policy.Recursive)
                continue;

            try
            {
                foreach (var subDir in current.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    // Never traverse into symlinks, junctions, or mount points.
                    if (subDir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    pending.Push(subDir);
                    if (policy.PruneEmptySubdirectories)
                        subdirectoriesToPrune.Add(subDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore inaccessible subdirectories.
            }
        }
    }

    private static bool HasAllowedExtension(string extension, string[] allowedExtensions)
    {
        foreach (string allowed in allowedExtensions)
        {
            if (extension.Equals(allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void TryDeleteEmptyDirectory(DirectoryInfo directory)
    {
        try
        {
            directory.Refresh();
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return;

            // recursive: false atomically succeeds only when strictly empty; never deletes non-empty directories.
            Directory.Delete(directory.FullName, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Directory still contains files/subdirectories or is in use.
        }
    }

    private static bool IsSafeLocalDirectory(DirectoryInfo directory)
    {
        if (!directory.Exists) return false;
        for (var current = directory; current != null; current = current.Parent)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
        }
        return true;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
