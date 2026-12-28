using LocalSendShelf.Core.Models;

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

    public static readonly IReadOnlySet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4",
        ".mov",
        ".mkv",
        ".webm",
        ".avi",
        ".m4v"
    };

    public static readonly IReadOnlySet<string> DocumentExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf",
        ".doc",
        ".docx",
        ".xls",
        ".xlsx",
        ".ppt",
        ".pptx",
        ".txt",
        ".md",
        ".rtf",
        ".csv",
        ".pages",
        ".numbers",
        ".key",
        ".odt",
        ".ods",
        ".odp",
        ".epub"
    };

    public static readonly IReadOnlySet<string> ArchiveExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".zip",
        ".rar",
        ".7z",
        ".tar",
        ".gz",
        ".tgz",
        ".bz2",
        ".xz"
    };

    public static readonly IReadOnlySet<string> SafeOpenExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Static images
        ".heic", ".heif", ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".avif",
        // Videos
        ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v",
        // Audio
        ".mp3", ".wav", ".m4a", ".flac", ".ogg", ".aac", ".wma",
        // Macro-free documents & plain text
        ".pdf", ".txt", ".md", ".rtf", ".csv",
        ".docx", ".xlsx", ".pptx",
        ".odt", ".ods", ".odp", ".epub",
        ".pages", ".numbers", ".key"
    };

    public static readonly IReadOnlySet<string> BlockedOpenExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".psd1",
        ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".sct", ".wsc", ".ws",
        ".msc", ".msi", ".msp", ".msu", ".msix", ".msixbundle", ".appx", ".appxbundle",
        ".scr", ".pif", ".cpl", ".reg", ".hta", ".jar", ".jnlp", ".lnk", ".url", ".inf",
        ".dll", ".sys", ".ocx", ".application", ".appref-ms", ".gadget", ".scf",
        ".sh", ".py", ".pyw", ".rb", ".pl", ".chm", ".iso", ".img", ".vhd", ".vhdx",
        ".rdp", ".diagcab", ".search-ms", ".searchConnector-ms", ".library-ms", ".settingcontent-ms",
        ".doc", ".xls", ".ppt", ".docm", ".xlsm", ".pptm", ".dotm", ".xltm", ".potm", ".xlam", ".ppam", ".iqy", ".slk",
        ".html", ".htm", ".mht", ".mhtml", ".svg"
    };

    public const long MaxLivePhotoCompanionSizeBytes = 30L * 1024 * 1024;
    public const int LivePhotoPairingWindowSeconds = 15;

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

    public static bool IsVideoExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension) && VideoExtensions.Contains(extension.Trim());

    public static bool IsPdfExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension)
        && extension.Trim().Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public static bool IsDocumentExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension) && DocumentExtensions.Contains(extension.Trim());

    public static bool IsArchiveExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension) && ArchiveExtensions.Contains(extension.Trim());

    public static ShelfFileCategory GetFileCategory(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return ShelfFileCategory.Other;

        string trimmed = extension.Trim();
        if (SupportedImageExtensions.Contains(trimmed))
            return ShelfFileCategory.Image;
        if (VideoExtensions.Contains(trimmed))
            return ShelfFileCategory.Video;
        if (DocumentExtensions.Contains(trimmed))
            return ShelfFileCategory.Document;
        return ShelfFileCategory.Other;
    }

    public static bool IsSafeToOpenWithDefaultApp(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        // Reject leading/trailing whitespace or trailing dots (Windows shell normalization bypass like "evil.exe. ")
        if (char.IsWhiteSpace(filePath[0]) || char.IsWhiteSpace(filePath[^1]) || filePath[^1] == '.')
            return false;

        // Reject UNC / network / device paths (\\server\share, //server/share, \\?\...)
        if (filePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            filePath.StartsWith("//", StringComparison.Ordinal))
            return false;

        // Reject NTFS Alternate Data Streams (any colon outside the drive-letter index 1)
        if (filePath[0] == ':' || (filePath.Length > 2 && filePath.IndexOf(':', 2) >= 0))
            return false;

        string? ext = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(ext) || ext.Length <= 1)
            return false;

        return SafeOpenExtensions.Contains(ext) && !BlockedOpenExtensions.Contains(ext);
    }

    public static bool IsLivePhotoStillExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return false;

        string trimmed = extension.Trim();
        return trimmed.Equals(".heic", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(".heif", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLivePhotoCompanionExtension(string? extension)
        => !string.IsNullOrWhiteSpace(extension)
        && extension.Trim().Equals(".mov", StringComparison.OrdinalIgnoreCase);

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
