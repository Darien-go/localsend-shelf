using System.IO;
using System.Text;
using System.Text.Json;
using LocalSendShelf.Core.Models;
using Xunit;

namespace LocalSendShelf.System.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void Save_FailedReplacementPreservesPreviousSettingsAndCleansUpTemp()
    {
        using var dir = new TempDirectory();
        var file = dir.FilePath("settings.json");
        var store = new JsonSettingsStore(file);
        var original = new AppSettings { AutoHideSeconds = 19 };
        store.Save(original);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Record.Exception(() => store.Save(new AppSettings()));
            Assert.True(failure is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(original, store.Load());
        Assert.Single(Directory.GetFiles(dir.Root));
    }

    [Fact]
    public void Save_CreatesAndReplacesIndentedUtf8Settings()
    {
        using var dir = new TempDirectory();
        var file = dir.FilePath(@"sub\settings.json");
        var store = new JsonSettingsStore(file);
        Assert.Equal(new AppSettings(), store.Load());
        var settings = new AppSettings
        {
            WatchDirectory = @"E:\接收资料\手机",
            AutoPopupOnArrival = false,
            AutoHideSeconds = 30,
            EnableAutoRecycleOriginals = true,
            AutoRecycleConfirmedByUser = true
        };
        store.Save(settings);
        Assert.Equal(settings, new JsonSettingsStore(file).Load());
        var updated = settings with { WatchDirectory = null, AutoRecycleConfirmedByUser = false };
        store.Save(updated);
        Assert.Equal(updated, store.Load());
        Assert.Contains("\n  \"", new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file)));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
    }

    [Theory]
    [InlineData("{\"EnableAutoRecycleOriginals\":true,")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    public void Load_InvalidSettingsReturnSafeDefaults(string content)
    {
        using var dir = new TempDirectory();
        var file = dir.FilePath("settings.json");
        File.WriteAllText(file, content);
        Assert.Equal(new AppSettings(), new JsonSettingsStore(file).Load());
    }

    [Fact]
    public void GroupLivePhotos_RoundTripsFalseAndDefaultsLegacyJsonToTrue()
    {
        using var dir = new TempDirectory();
        var file = dir.FilePath("settings.json");
        var store = new JsonSettingsStore(file);

        var disabled = new AppSettings { GroupLivePhotos = false, AutoHideSeconds = 12 };
        store.Save(disabled);
        AppSettings reloaded = new JsonSettingsStore(file).Load();
        Assert.False(reloaded.GroupLivePhotos);
        Assert.Equal(12, reloaded.AutoHideSeconds);

        // Legacy v1.0.0 settings.json omitting GroupLivePhotos must default to true.
        File.WriteAllText(file, """
            {
              "AutoPopupOnArrival": true,
              "AutoHideSeconds": 15,
              "IncludeNonImageFiles": true
            }
            """);
        AppSettings legacy = new JsonSettingsStore(file).Load();
        Assert.True(legacy.GroupLivePhotos);
        Assert.Equal(15, legacy.AutoHideSeconds);
        Assert.True(legacy.IncludeNonImageFiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Discovery_ReadsUtf8FlutterPath(bool bom)
    {
        using var dir = new TempDirectory();
        var file = dir.FilePath("settings.json");
        File.WriteAllText(file, """{"flutter.ls_destination":"E:\\手机相册\\接收 图片"}""", new UTF8Encoding(bom));
        Assert.Equal(@"E:\手机相册\接收 图片", LocalSendDiscoveryService.ReadDestination(file));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{\"flutter.ls_destination\":123}")]
    [InlineData("{\"ls_destination\":\"wrong\"}")]
    public void Discovery_IgnoresMissingOrInvalidFile(string json)
    {
        using var dir = new TempDirectory();
        var file = dir.FilePath("settings.json");
        Assert.Null(LocalSendDiscoveryService.ReadDestination(file));
        File.WriteAllText(file, json);
        Assert.Null(LocalSendDiscoveryService.ReadDestination(file));
    }

    [Fact]
    public void Discovery_ReportsSourceAndActualDirectoryState()
    {
        var result = new LocalSendDiscoveryService().DetectReceiveDirectory();
        Assert.False(string.IsNullOrWhiteSpace(result.SourceDescription));
        Assert.True(Path.IsPathFullyQualified(result.DetectedPath!));
        Assert.Equal(Directory.Exists(result.DetectedPath), result.DirectoryExists);
    }

    [Fact]
    public void Discovery_GetSystemDownloadsDirectory_UsesKnownFolderAndFallsBackOnFailure()
    {
        string redirected = @"D:\MovedUsers\Demo\Downloads";
        Assert.Equal(redirected, LocalSendDiscoveryService.ResolveSystemDownloadsDirectory(() => (0, redirected)));

        string expectedFallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Assert.Equal(expectedFallback, LocalSendDiscoveryService.ResolveSystemDownloadsDirectory(() => (unchecked((int)0x80004005), null)));
        Assert.Equal(expectedFallback, LocalSendDiscoveryService.ResolveSystemDownloadsDirectory(() => (0, "   ")));
        Assert.Equal(expectedFallback, LocalSendDiscoveryService.ResolveSystemDownloadsDirectory(() => (0, "relative\\Downloads")));
        Assert.Equal(expectedFallback, LocalSendDiscoveryService.ResolveSystemDownloadsDirectory(() => throw new IOException("simulated")));

        string actual = new LocalSendDiscoveryService().GetSystemDownloadsDirectory();
        Assert.False(string.IsNullOrWhiteSpace(actual));
        Assert.True(Path.IsPathFullyQualified(actual));
    }

    [Fact]
    public void Discovery_EnumerateMsixCandidates_FindsStoreLocalSendConfigsAndDetectsDestination()
    {
        using var dir = new TempDirectory();
        string localAppData = dir.FilePath("LocalAppData");
        string msixPkg = Path.Combine(localAppData, "Packages", "org.localsend.LocalSend_1234567890abc");
        string otherPkg = Path.Combine(localAppData, "Packages", "Microsoft.OtherApp_abcdef");
        string receiveDir = dir.FilePath("ReceivedFromPhone");
        Directory.CreateDirectory(receiveDir);
        Directory.CreateDirectory(otherPkg);

        string sharedPrefs = Path.Combine(msixPkg, "LocalCache", "Roaming", "org.localsend", "localsend_app", "shared_preferences.json");
        string settingsJson = Path.Combine(msixPkg, "LocalCache", "Roaming", "LocalSend", "LocalSend", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(sharedPrefs)!);
        File.WriteAllText(sharedPrefs, $$"""{"flutter.ls_destination": {{JsonSerializer.Serialize(receiveDir)}}}""");

        var candidates = LocalSendDiscoveryService.EnumerateMsixCandidates(localAppData).ToList();
        Assert.Equal(2, candidates.Count);
        Assert.Contains(candidates, c => string.Equals(c.File, sharedPrefs, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(candidates, c => string.Equals(c.File, settingsJson, StringComparison.OrdinalIgnoreCase));

        var probe = LocalSendDiscoveryService.DetectReceiveDirectory(candidates, () => dir.FilePath("FallbackDownloads"));
        Assert.Equal(receiveDir, probe.DetectedPath);
        Assert.True(probe.DirectoryExists);
        Assert.Contains("shared_preferences.json", probe.SourceDescription);
    }
}
