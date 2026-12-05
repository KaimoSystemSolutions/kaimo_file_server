using System.Globalization;
using System.Security.Claims;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Middleware;
using Microsoft.AspNetCore.Http;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Helpers;

/// <summary>
/// The interface language is the global default ("app.language") unless the signed-in user
/// saved an own language; that one is applied on the Blazor hub, where the circuit starts.
/// </summary>
public class ConfigLocalizationMiddlewareTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static async Task<string> CultureFor(string path, string? userLanguage, bool signedIn = true, string global = "de")
    {
        var config = new Mock<IConfigRepository>();
        config.Setup(c => c.GetStringAsync("app.language", "de")).ReturnsAsync(global);
        var users = new Mock<IUserRepository>();
        users.Setup(u => u.GetPreferredLanguageAsync(UserId)).ReturnsAsync(userLanguage);

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (signedIn)
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test"));

        string? seen = null;
        var middleware = new ConfigLocalizationMiddleware(_ =>
        {
            seen = CultureInfo.CurrentUICulture.Name;
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(context, config.Object, users.Object);
        return seen!;
    }

    [Fact]
    public async Task Own_language_wins_on_the_blazor_hub()
        => Assert.Equal("en", await CultureFor("/_blazor", "en"));

    [Fact]
    public async Task Without_an_own_language_the_global_default_applies()
        => Assert.Equal("de", await CultureFor("/_blazor", null));

    [Fact]
    public async Task Unsupported_own_language_falls_back_to_the_global_default()
        => Assert.Equal("en", await CultureFor("/_blazor", "fr", global: "en"));

    [Fact]
    public async Task Anonymous_requests_use_the_global_default()
        => Assert.Equal("de", await CultureFor("/_blazor", "en", signedIn: false));

    [Fact]
    public async Task Other_paths_use_the_global_default_without_a_user_lookup()
        => Assert.Equal("de", await CultureFor("/api/v1/files", "en"));
}
