using System.IO;
using System.Text.Json;
using LocalSendShelf.Core.Abstractions;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Models;

namespace LocalSendShelf.System;

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _settingsFilePath;

    public JsonSettingsStore() : this(AppConstants.GetDefaultSettingsFilePath()) { }

    public JsonSettingsStore(string settingsFilePath)
    {
        _settingsFilePath = Path.GetFullPath(settingsFilePath);
    }

    public AppSettings Load()
    {
        try
        {
            using var stream = File.Open(_settingsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var loaded = JsonSerializer.Deserialize<AppSettings>(stream) ?? new AppSettings();
            return Sanitize(loaded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    private static AppSettings Sanitize(AppSettings settings) => settings with
    {
        AutoHideSeconds = Math.Clamp(settings.AutoHideSeconds, 3, 300),
        BatchWindowSeconds = Math.Clamp(settings.BatchWindowSeconds, 1, 60),
        HeicJpegQuality = Math.Clamp(settings.HeicJpegQuality, 60, 100),
        MaxCacheSizeBytes = Math.Clamp(settings.MaxCacheSizeBytes, 32L * 1024 * 1024, 8L * 1024 * 1024 * 1024),
        CacheTtlHours = Math.Clamp(settings.CacheTtlHours, 1, 720),
        AutoDismissAfterMinutes = Math.Clamp(settings.AutoDismissAfterMinutes, 5, 10080),
        AutoRecycleAfterHours = Math.Clamp(settings.AutoRecycleAfterHours, 1, 720)
    };

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_settingsFilePath)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings, Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
