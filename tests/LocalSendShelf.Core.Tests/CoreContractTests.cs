using LocalSendShelf.Core.Constants;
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
    }
}
