using System.Globalization;
using LocalSendShelf.Core.Constants;
using LocalSendShelf.Core.Localization;
using LocalSendShelf.Core.Models;
using Xunit;

namespace LocalSendShelf.Core.Tests;

public sealed class CoreContractTests
{
    [Theory]
    [InlineData("IMG_0001.HEIC", true, true)]
    [InlineData("photo.heif", true, true)]
    [InlineData("pic.JPG", true, false)]
    [InlineData("pic.jpeg", true, false)]
    [InlineData("shot.png", true, false)]
    [InlineData("anim.webp", true, false)]
    [InlineData("clip.mov", false, false)]
    [InlineData("doc.pdf", false, false)]
    [InlineData("temp.tmp", false, false)]
    public void ImageExtensionHelpers_FilterStaticImagesAccurately(
        string fileName,
        bool expectedSupported,
        bool expectedHeic)
    {
        Assert.Equal(expectedSupported, AppConstants.IsSupportedImageFile(fileName));
        Assert.Equal(expectedHeic, AppConstants.IsHeicFile(fileName));
    }

    [Theory]
    [InlineData("IMG_0001.HEIC", false, true)]
    [InlineData("IMG_0001.HEIC", true, true)]
    [InlineData("clip.mov", false, false)]
    [InlineData("clip.mov", true, true)]
    [InlineData("invoice.pdf", true, true)]
    [InlineData("archive.zip", true, true)]
    [InlineData("download.crdownload", true, false)]
    [InlineData("partial.part", true, false)]
    [InlineData("temp.tmp", true, false)]
    [InlineData("desktop.ini", true, false)]
    [InlineData("Thumbs.db", true, false)]
    [InlineData(".hidden.jpg", true, false)]
    [InlineData("~$doc.docx", true, false)]
    public void ShelfFileHelper_FiltersIgnoredAndRespectsNonImageToggle(
        string fileName,
        bool includeNonImages,
        bool expected)
    {
        Assert.Equal(expected, AppConstants.IsSupportedShelfFile(fileName, includeNonImages));
    }

    [Fact]
    public void UiStrings_ResolvesAutoAndExplicitLanguages()
    {
        Assert.False(UiStrings.ResolveIsEnglish("auto", new CultureInfo("zh-CN")));
        Assert.False(UiStrings.ResolveIsEnglish("auto", new CultureInfo("zh-TW")));
        Assert.True(UiStrings.ResolveIsEnglish("auto", new CultureInfo("en-US")));
        Assert.True(UiStrings.ResolveIsEnglish("auto", new CultureInfo("ja-JP")));
        Assert.True(UiStrings.ResolveIsEnglish("en-US", new CultureInfo("zh-CN")));
        Assert.False(UiStrings.ResolveIsEnglish("zh-CN", new CultureInfo("en-US")));
        Assert.Equal("auto", UiStrings.NormalizeLanguageSetting("unknown"));
    }

    [Fact]
    public void AppSettings_DefaultsRespectSafetyBoundaries()
    {
        var defaults = new AppSettings();

        Assert.False(defaults.EnableAutoRecycleOriginals);
        Assert.False(defaults.AutoRecycleConfirmedByUser);
        Assert.False(defaults.LaunchAtStartup);
        Assert.True(defaults.EnableAutoDismissFromShelf);
        Assert.Equal(360, defaults.AutoDismissAfterMinutes);
        Assert.True(defaults.AutoPopupOnArrival);
        Assert.True(defaults.SuppressPopupInFullscreen);
        Assert.True(defaults.AutoHideSeconds > 0);
        Assert.Equal("auto", defaults.UiLanguage);
        Assert.True(defaults.IncludeNonImageFiles);
    }
}
