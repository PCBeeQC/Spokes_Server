namespace Spokes_Server.Tests.Components.UI;

using Spokes_Server.Components.UI;

public class LightboxMediaItemTests
{
    [Theory]
    [InlineData("/spokesapi/files/test.png")]
    [InlineData("/internal/attachments/test.pdf")]
    [InlineData("/custom/path/image.jpg")]
    public void ThumbnailUrl_WhenHasServerThumbnailIsFalse_ReturnsFilePath(string filePath)
    {
        var item = new LightboxMediaItem
        {
            HasServerThumbnail = false,
            FilePath = filePath
        };

        Assert.Equal(filePath, item.ThumbnailUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ThumbnailUrl_WhenFilePathIsNullOrWhiteSpace_ReturnsFilePath(string? filePath)
    {
        var item = new LightboxMediaItem
        {
            HasServerThumbnail = true,
            FilePath = filePath!
        };

        Assert.Equal(filePath, item.ThumbnailUrl);
    }

    [Theory]
    [InlineData("/spokesapi/files/photo.jpg", "/spokesapi/files/thumb/photo.jpg")]
    [InlineData("/internal/attachments/doc.pdf", "/internal/attachments/thumb/doc.pdf")]
    [InlineData("/spokesapi/attachments/chan/photo.png", "/spokesapi/attachments/thumb/chan/photo.png")]
    public void ThumbnailUrl_WhenHasServerThumbnailIsTrue_RewritesSupportedPrefixesToThumbPath(string filePath, string expectedThumbnailUrl)
    {
        var item = new LightboxMediaItem
        {
            HasServerThumbnail = true,
            FilePath = filePath
        };

        Assert.Equal(expectedThumbnailUrl, item.ThumbnailUrl);
    }

    [Theory]
    [InlineData("/custom/path/img.png")]
    [InlineData("https://example.com/image.png")]
    [InlineData("/other/files/photo.jpg")]
    public void ThumbnailUrl_WhenHasServerThumbnailIsTrue_AndFilePathIsOtherPath_ReturnsFilePathUnchanged(string filePath)
    {
        var item = new LightboxMediaItem
        {
            HasServerThumbnail = true,
            FilePath = filePath
        };

        Assert.Equal(filePath, item.ThumbnailUrl);
    }
}
