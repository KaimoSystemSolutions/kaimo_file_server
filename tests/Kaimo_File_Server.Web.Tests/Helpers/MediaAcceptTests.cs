using Kaimo_File_Server.Web.Helpers;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Helpers;

/// <summary>The accept list of a photo/video picker, narrowed to the extensions an upload link allows.</summary>
public class MediaAcceptTests
{
    [Theory]
    [InlineData("", "image/*,video/*")]
    [InlineData(".jpg,.jpeg,.mp4", "image/jpeg,video/mp4")]
    [InlineData(".heic,.heif", "image/heic,image/heif")]
    [InlineData(".docx,.png,.mp3", "image/png")]
    [InlineData(".pdf,.zip", null)]
    public void GetMediaAccept_KeepsOnlyImagesAndVideos(string allowed, string? expected)
        => Assert.Equal(expected, FileHelper.GetMediaAccept(allowed.Split(',', StringSplitOptions.RemoveEmptyEntries)));
}
