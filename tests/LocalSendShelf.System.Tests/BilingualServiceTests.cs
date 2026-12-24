using System.IO;
using System.Text.Json;
using LocalSendShelf.Core.Localization;
using Xunit;

namespace LocalSendShelf.System.Tests;

[CollectionDefinition("UiStrings", DisableParallelization = true)]
public sealed class UiStringsCollectionDefinition;

[Collection("UiStrings")]
public sealed class BilingualServiceTests
{
    [Fact]
    public void Discovery_SourceDescriptions_SwitchBetweenChineseAndEnglish()
    {
        string original = UiStrings.ConfiguredLanguage;
        using var dir = new TempDirectory();
        string receiveDir = dir.FilePath("Received");
        Directory.CreateDirectory(receiveDir);
        string settingsPath = dir.FilePath("settings.json");
        File.WriteAllText(settingsPath, $$"""{"flutter.ls_destination": {{JsonSerializer.Serialize(receiveDir)}}}""");
        string missingFallback = dir.FilePath("MissingDownloads");

        try
        {
            UiStrings.SetLanguage(UiStrings.ZhCn);
            var zhHit = LocalSendDiscoveryService.DetectReceiveDirectory(
                [(settingsPath, UiStrings.T("Microsoft Store 版 LocalSend 配置", "Microsoft Store LocalSend settings"))],
                () => receiveDir);
            Assert.Contains("Microsoft Store 版 LocalSend 配置", zhHit.SourceDescription);
            Assert.Contains("（settings.json）", zhHit.SourceDescription);

            var zhFallbackExists = LocalSendDiscoveryService.DetectReceiveDirectory([], () => receiveDir);
            Assert.Contains("系统下载目录", zhFallbackExists.SourceDescription);
            Assert.True(zhFallbackExists.DirectoryExists);

            var zhFallbackMissing = LocalSendDiscoveryService.DetectReceiveDirectory([], () => missingFallback);
            Assert.Contains("不存在或无法访问", zhFallbackMissing.SourceDescription);
            Assert.False(zhFallbackMissing.DirectoryExists);

            UiStrings.SetLanguage(UiStrings.EnUs);
            var enHit = LocalSendDiscoveryService.DetectReceiveDirectory(
                [(settingsPath, UiStrings.T("Microsoft Store 版 LocalSend 配置", "Microsoft Store LocalSend settings"))],
                () => receiveDir);
            Assert.Contains("Microsoft Store LocalSend settings", enHit.SourceDescription);
            Assert.Contains("(settings.json)", enHit.SourceDescription);

            var enFallbackExists = LocalSendDiscoveryService.DetectReceiveDirectory([], () => receiveDir);
            Assert.Contains("system Downloads folder", enFallbackExists.SourceDescription);
            Assert.True(enFallbackExists.DirectoryExists);

            var enFallbackMissing = LocalSendDiscoveryService.DetectReceiveDirectory([], () => missingFallback);
            Assert.Contains("missing or inaccessible", enFallbackMissing.SourceDescription);
            Assert.False(enFallbackMissing.DirectoryExists);
        }
        finally
        {
            UiStrings.SetLanguage(original);
        }
    }

    [Fact]
    public Task TrayService_RefreshLabels_UpdatesBilingualContextMenuTexts()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            string original = UiStrings.ConfiguredLanguage;
            try
            {
                UiStrings.SetLanguage(UiStrings.ZhCn);
                using var tray = new TrayService();
                tray.Initialize();

                Assert.Equal(
                    ["显示 / 隐藏面板", "打开接收文件夹", "设置...", "退出"],
                    tray.GetMenuItemTexts());

                UiStrings.SetLanguage(UiStrings.EnUs);
                Assert.Equal(
                    ["Show / Hide Shelf", "Open Receive Folder", "Settings...", "Exit"],
                    tray.GetMenuItemTexts());

                UiStrings.SetLanguage(UiStrings.ZhCn);
                tray.RefreshLabels();
                Assert.Equal(
                    ["显示 / 隐藏面板", "打开接收文件夹", "设置...", "退出"],
                    tray.GetMenuItemTexts());

                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
            finally
            {
                UiStrings.SetLanguage(original);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
