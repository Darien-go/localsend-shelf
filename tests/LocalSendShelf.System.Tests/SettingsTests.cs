using System.IO;
using System.Text;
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
}
