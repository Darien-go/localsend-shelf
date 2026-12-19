using ImageMagick;

namespace LocalSendShelf.Image;

internal static class CacheFiles
{
    private static readonly string[] Directories = ["thumbs", "converted"];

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

    public static void WriteJpeg(MagickImage image, string path, int quality, CancellationToken ct)
    {
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        SweepLock.EnterReadLock();
        try
        {
            ct.ThrowIfCancellationRequested();
            image.Quality = (uint)quality;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                image.Write(output, MagickFormat.Jpeg);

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
            long total = 0;
            foreach (string name in Directories)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var directory = new DirectoryInfo(Path.Combine(root, name));
                    if (!IsSafeLocalDirectory(directory))
                        continue;

                    foreach (var file in directory.EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        // Only ever touch Shelf's own generated artifacts (.jpg / .tmp).
                        if (!file.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                            !file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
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
                    // The directory may be unavailable. Still clean the other cache.
                }
            }

            if (total <= maxBytes)
                return;

            foreach (var file in retained.OrderBy(file => file.LastAccessTimeUtc))
            {
                ct.ThrowIfCancellationRequested();
                if (total <= maxBytes)
                    break;
                if (TryDelete(file.FullName))
                    total -= file.Length;
            }
        }
        finally
        {
            SweepLock.ExitWriteLock();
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
