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
        Assert.True(defaults.GroupLivePhotos);
    }

    [Theory]
    [InlineData(".heic", ShelfFileCategory.Image)]
    [InlineData(".PNG", ShelfFileCategory.Image)]
    [InlineData(".mp4", ShelfFileCategory.Video)]
    [InlineData(".MOV", ShelfFileCategory.Video)]
    [InlineData(".pdf", ShelfFileCategory.Document)]
    [InlineData(".docx", ShelfFileCategory.Document)]
    [InlineData(".zip", ShelfFileCategory.Other)]
    [InlineData("", ShelfFileCategory.Other)]
    public void FileCategory_MapsExtensionsConsistently(string extension, ShelfFileCategory expected)
    {
        Assert.Equal(expected, AppConstants.GetFileCategory(extension));
    }

    [Theory]
    [InlineData(@"C:\Receive\clip.mp4", true)]
    [InlineData(@"C:\Receive\report.pdf", true)]
    [InlineData(@"C:\Receive\photo.heic", true)]
    [InlineData(@"C:\Receive\notes.docx", true)]
    [InlineData(@"C:\Receive\voice.m4a", true)]
    [InlineData(@"C:\Receive\setup.exe", false)]
    [InlineData(@"C:\Receive\run.bat", false)]
    [InlineData(@"C:\Receive\script.ps1", false)]
    [InlineData(@"C:\Receive\payload.vbs", false)]
    [InlineData(@"C:\Receive\shortcut.lnk", false)]
    [InlineData(@"C:\Receive\installer.msi", false)]
    [InlineData(@"C:\Receive\package.msix", false)]
    [InlineData(@"C:\Receive\macro.docm", false)]
    [InlineData(@"C:\Receive\macro.xlsm", false)]
    [InlineData(@"C:\Receive\legacy.doc", false)]
    [InlineData(@"C:\Receive\silent.pyw", false)]
    [InlineData(@"C:\Receive\remote.rdp", false)]
    [InlineData(@"C:\Receive\scriptlet.sct", false)]
    [InlineData(@"C:\Receive\page.html", false)]
    [InlineData(@"C:\Receive\vector.svg", false)]
    [InlineData(@"C:\Receive\disk.iso", false)]
    [InlineData(@"C:\Receive\archive.zip", false)]
    [InlineData(@"C:\Receive\evil.exe. ", false)]
    [InlineData(@"C:\Receive\evil.exe.", false)]
    [InlineData(@"C:\Receive\evil.exe:safe.pdf", false)]
    [InlineData(@"\\fileserver\share\clip.mp4", false)]
    [InlineData(@"C:\Receive\noextension", false)]
    [InlineData("", false)]
    public void IsSafeToOpenWithDefaultApp_EnforcesStrictLocalAllowlist(string path, bool expected)
    {
        Assert.Equal(expected, AppConstants.IsSafeToOpenWithDefaultApp(path));
    }

    [Theory]
    [InlineData(".heic", true, false)]
    [InlineData(".HEIF", true, false)]
    [InlineData(".jpg", true, false)]
    [InlineData(".jpeg", true, false)]
    [InlineData(".png", false, false)]
    [InlineData(".mov", false, true)]
    [InlineData(".MOV", false, true)]
    [InlineData(".mp4", false, false)]
    public void LivePhotoExtensionHelpers_MatchAppleStillsAndMovCompanions(
        string ext, bool expectedStill, bool expectedCompanion)
    {
        Assert.Equal(expectedStill, AppConstants.IsLivePhotoStillExtension(ext));
        Assert.Equal(expectedCompanion, AppConstants.IsLivePhotoCompanionExtension(ext));
    }
}
