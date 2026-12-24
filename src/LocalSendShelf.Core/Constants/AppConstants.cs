namespace LocalSendShelf.Core.Constants;

public static class AppConstants
{
    public const string AppName = "LocalSend Shelf";
    public const string StartupRegistryValueName = "LocalSendShelf";

    public static readonly IReadOnlySet<string> SupportedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".heic",
        ".heif",
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".bmp",
        ".gif"
    };

    public static readonly IReadOnlySet<string> HeicExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".heic",
        ".heif"
    };

    public static readonly IReadOnlySet<string> IgnoredTransferExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp",
        ".temp",
        ".part",
        ".partial",
        ".crdownload",
        ".download",
        ".opdownload",
        ".ini",
        ".db",
        ".lnk",
        ".url",
        ".bak"
    };

    public static bool IsSupportedImageExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension) && SupportedImageExtensions.Contains(extension.Trim());

    public static bool IsIgnoredTransferFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return true;

        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName))
            return true;

        if (fileName[0] == '.' || fileName[0] == '~')
            return true;

        if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase))
            return true;

        string? ext = Path.GetExtension(fileName);
        return !string.IsNullOrWhiteSpace(ext) && IgnoredTransferExtensions.Contains(ext.Trim());
    }

    public static bool IsSupportedShelfFile(string? filePath, bool includeNonImageFiles)
    {
        if (IsIgnoredTransferFile(filePath))
            return false;

        if (IsSupportedImageFile(filePath))
            return true;

        return includeNonImageFiles;
    }

    public static bool IsSupportedImageFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string? ext = Path.GetExtension(filePath);
        return IsSupportedImageExtension(ext);
    }

    public static bool IsHeicFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        string? ext = Path.GetExtension(filePath);
        return !string.IsNullOrWhiteSpace(ext) && HeicExtensions.Contains(ext);
    }

    public static string GetDefaultAppDataDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalSendShelf");

    public static string GetDefaultCacheDirectory()
        => Path.Combine(GetDefaultAppDataDirectory(), "cache");

    public static string GetDefaultSettingsFilePath()
        => Path.Combine(GetDefaultAppDataDirectory(), "settings.json");

    public static string GetDefaultSessionFilePath()
        => Path.Combine(GetDefaultAppDataDirectory(), "session.json");
}
