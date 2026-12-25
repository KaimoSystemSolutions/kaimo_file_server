using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>A link accepts 4 GiB per file unless it says otherwise; the settings allow up to 30 GiB.</summary>
public sealed class ShareLinkSizeLimitTests
{
    private const long GiB = 1L << 30;

    [Theory]
    [InlineData(30 * GiB, 30 * GiB)]
    [InlineData(31 * GiB, 30 * GiB)]
    [InlineData(1000, 1000)]
    [InlineData(0, 4 * GiB)]
    public void GlobalCeiling_GoesUpTo30GiB(long stored, long expected)
    {
        var settings = new ShareLinkSettings { MaxUploadFileSizeBytes = stored };
        settings.Normalize();
        Assert.Equal(expected, settings.MaxUploadFileSizeBytes);
    }

    [Fact]
    public void RaisedCeiling_AppliesOnlyToLinksThatAskForMore()
    {
        var settings = new ShareLinkSettings { MaxUploadFileSizeBytes = 30 * GiB };
        Assert.Equal(4 * GiB, settings.EffectiveMaxFileSize(new ShareLink()));
        Assert.Equal(20 * GiB, settings.EffectiveMaxFileSize(new ShareLink { MaxFileSizeBytes = 20 * GiB }));
        Assert.Equal(4 * GiB, settings.DefaultLinkFileSizeBytes);
    }

    [Fact]
    public void LoweredCeiling_LowersTheDefaultToo()
        => Assert.Equal(GiB, new ShareLinkSettings { MaxUploadFileSizeBytes = GiB }.DefaultLinkFileSizeBytes);
}
