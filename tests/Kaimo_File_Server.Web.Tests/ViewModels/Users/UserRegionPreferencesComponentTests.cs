using Bunit;
using Kaimo_File_Server.Web.Components.Pages.Users.Components;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.ViewModels;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Users;

public partial class UserRegionPreferencesViewModelTests
{
    // The section is rarely needed, so it starts closed and the user opens it when wanted.
    [Fact]
    public void Section_starts_collapsed()
    {
        using var ctx = new BunitContext();
        var config = new Mock<IConfigRepository>();
        config.Setup(c => c.GetStringAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync((string _, string fallback) => fallback);
        ctx.Services.AddSingleton(new UserRegionPreferencesViewModel(
            new Mock<AuthenticationStateProvider>().Object, _users.Object, config.Object,
            NullLogger<UserRegionPreferencesViewModel>.Instance));
        ctx.Services.AddSingleton(new DateFormatService(config.Object));
        ctx.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(Services.MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));

        var cut = ctx.Render<UserRegionPreferences>(p => p.Add(c => c.User, _anna));

        Assert.False(cut.Find("details.detail-section-group").HasAttribute("open"));
    }
}
