using System.Globalization;
using Kaimo_File_Server.Web.DynamicHelpers;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Hosting;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

public class AssetProviderTests
{
    /// <summary>
    /// A decimal comma is invalid in SVG: the browser then draws the icon with its default
    /// width of 1, which made every icon of the German UI thinner than designed.
    /// </summary>
    [Fact]
    public void StrokeWidth_IsWrittenWithADecimalPoint_InEveryLanguage()
    {
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            string svg = new AssetProvider(env.Object).SVG("plus.svg", new SvgOptions(StrokeWidth: 2.25f)).Value;

            Assert.Contains("stroke-width=\"2.25\"", svg);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
