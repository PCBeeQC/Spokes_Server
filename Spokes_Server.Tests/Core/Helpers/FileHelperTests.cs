using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Tests.Core.Helpers;

public class FileHelperTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("photo.jpg", true)]
    [InlineData("PHOTO.JPEG", true)]
    [InlineData("pic.Png", true)]
    [InlineData("test.gif", true)]
    [InlineData("graphic.WEBP", true)]
    [InlineData("image.Bmp", true)]
    [InlineData("path/to/nested/file.jpg", true)]
    [InlineData("document.pdf", false)]
    [InlineData("notes.txt", false)]
    [InlineData("video.mp4", false)]
    [InlineData("audio.mp3", false)]
    [InlineData("archive.zip", false)]
    [InlineData("fileWithoutExtension", false)]
    public void IsImageFile_ReturnsExpected(string? fileName, bool expected)
    {
        Assert.Equal(expected, FileHelper.IsImageFile(fileName!));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("clip.mp4", true)]
    [InlineData("clip.MP4", true)]
    [InlineData("movie.webm", true)]
    [InlineData("stream.mov", true)]
    [InlineData("video.ogg", true)]
    [InlineData("sample.avi", true)]
    [InlineData("recording.mkv", true)]
    [InlineData("path/to/movie.MKV", true)]
    [InlineData("document.pdf", false)]
    [InlineData("photo.jpg", false)]
    [InlineData("audio.mp3", false)]
    [InlineData("notes.txt", false)]
    [InlineData("fileWithoutExtension", false)]
    public void IsVideoFile_ReturnsExpected(string? fileName, bool expected)
    {
        Assert.Equal(expected, FileHelper.IsVideoFile(fileName!));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("song.mp3", true)]
    [InlineData("audio.WAV", true)]
    [InlineData("sound.webm", true)]
    [InlineData("track.weba", true)]
    [InlineData("podcast.ogg", true)]
    [InlineData("voice.m4a", true)]
    [InlineData("music.aac", true)]
    [InlineData("path/to/track.AAC", true)]
    [InlineData("document.pdf", false)]
    [InlineData("photo.jpg", false)]
    [InlineData("video.mp4", false)]
    [InlineData("notes.txt", false)]
    [InlineData("archive.zip", false)]
    [InlineData("fileWithoutExtension", false)]
    public void IsAudioFile_ReturnsExpected(string? fileName, bool expected)
    {
        Assert.Equal(expected, FileHelper.IsAudioFile(fileName!));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    [InlineData("photo.jpg", null, true)]
    [InlineData("photo.jpg", "application/octet-stream", true)]
    [InlineData("clip.mp4", null, true)]
    [InlineData("clip.mov", "application/octet-stream", true)]
    [InlineData("clip.mkv", "", true)]
    [InlineData("clip.webm", "video/webm", true)]
    [InlineData("clip.webm", "audio/webm", false)]
    [InlineData("audio.ogg", "audio/ogg", false)]
    [InlineData("audio.mp4", "audio/mp4", false)]
    [InlineData("VoiceMessage_2026-01-01.ogg", "audio/ogg", false)]
    [InlineData("VoiceMessage_2026-01-01.ogg", "", false)]
    [InlineData("VoiceMessage_2026-01-01.webm", "audio/webm;codecs=opus", false)]
    [InlineData("VoiceMessage_2026-01-01.weba", "audio/webm", false)]
    [InlineData("doc.pdf", null, false)]
    [InlineData("file.bin", "image/png", true)]
    [InlineData("file.bin", "video/mp4", true)]
    [InlineData("file.bin", "application/pdf", false)]
    [InlineData("file.bin", "text/plain", false)]
    public void IsMediaFile_ValidatesContentTypeAndExtension(string? fileName, string? contentType, bool expected)
    {
        var result = FileHelper.IsMediaFile(fileName, contentType);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("photo.jpg", "image/jpeg", true)]
    [InlineData("photo.jpg", "application/octet-stream", true)]
    [InlineData("photo.jpg", null, true)]
    [InlineData("blob.bin", "image/webp", true)]
    [InlineData("clip.mp4", "video/mp4", false)]
    [InlineData("photo.jpg", "video/mp4", false)]
    [InlineData("VoiceMessage_2026.ogg", "audio/ogg", false)]
    public void IsImageMedia_DistinguishesImagesFromOtherTypes(string? fileName, string? contentType, bool expected)
    {
        Assert.Equal(expected, FileHelper.IsImageMedia(fileName, contentType));
    }

    [Theory]
    [InlineData("clip.mp4", "video/mp4", true)]
    [InlineData("clip.mov", "video/quicktime", true)]
    [InlineData("clip.mkv", "application/octet-stream", true)]
    [InlineData("clip.webm", null, true)]
    [InlineData("blob.bin", "video/mp4; codecs=avc1", true)]
    [InlineData("clip.webm", "audio/webm", false)]
    [InlineData("clip.ogg", "audio/ogg", false)]
    [InlineData("VoiceMessage_2026.ogg", "audio/ogg", false)]
    [InlineData("VoiceMessage_2026.ogg", null, false)]
    [InlineData("photo.jpg", "image/jpeg", false)]
    public void IsVideoMedia_DistinguishesVideosFromAudioAndVoiceMemos(string? fileName, string? contentType, bool expected)
    {
        Assert.Equal(expected, FileHelper.IsVideoMedia(fileName, contentType));
    }

    [Theory]
    [InlineData("photo.jpg", null, "image/jpeg")]
    [InlineData("image.png", null, "image/png")]
    [InlineData("video.mp4", null, "video/mp4")]
    [InlineData("document.pdf", null, "application/pdf")]
    [InlineData("custom.unknown", "custom/mime", "custom/mime")]
    [InlineData("custom.unknown", null, "application/octet-stream")]
    public void GetContentType_ResolvesAccurately(string fileName, string? fallback, string expected)
    {
        var result = FileHelper.GetContentType(fileName, fallback);
        Assert.Equal(expected, result);
    }
}
