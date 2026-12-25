using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>
/// The visitor cookie of public links: as hardened as the login cookie, unreadable and
/// unforgeable, bound to one link, and shared by all tabs of a browser.
/// </summary>
public sealed class PublicVisitorSessionTests
{
    private readonly FakeLinkBrowser _browser = FakeLinkBrowser.Create();
    private readonly Guid _link = Guid.NewGuid();

    [Fact]
    public async Task Cookie_IsHardenedLikeTheLoginCookie_AndShowsNothing()
    {
        await _browser.OpenTab().SyncAsync(_link, v => v with { Folder = "Fritz" });

        var header = _browser.LastSetCookie.ToLowerInvariant();
        Assert.StartsWith("__secure-kaimo_link=", header);
        Assert.Contains("httponly", header);
        Assert.Contains("; secure", header);
        Assert.Contains("samesite=strict", header);
        Assert.Contains($"path=/auth/link/{_link:n}", header);
        Assert.DoesNotContain("domain=", header);
        Assert.DoesNotContain("fritz", header);
    }

    [Fact]
    public async Task SecondTab_IsTheSameVisitor()
    {
        var first = await _browser.OpenTab().SyncAsync(_link, v => v with { Folder = "Fritz" });
        var second = await _browser.OpenTab().SyncAsync(_link);

        Assert.Equal(first.VisitorId, second.VisitorId);
        Assert.Equal("Fritz", second.Folder);
    }

    [Fact]
    public async Task OtherLink_AndOtherBrowser_AreOtherVisitors()
    {
        var visitor = await _browser.OpenTab().SyncAsync(_link, v => v with { Folder = "Fritz" });

        var otherLink = await _browser.OpenTab().SyncAsync(Guid.NewGuid());
        var otherBrowser = await FakeLinkBrowser.Create().OpenTab().SyncAsync(_link);

        Assert.Null(otherLink.Folder);
        Assert.NotEqual(visitor.VisitorId, otherLink.VisitorId);
        Assert.Null(otherBrowser.Folder);
        Assert.NotEqual(visitor.VisitorId, otherBrowser.VisitorId);
    }

    [Fact]
    public async Task BrowserWithoutCookie_KeepsTheVisitorInThePage()
    {
        _browser.Offline = true;
        var tab = _browser.OpenTab();

        var named = await tab.SyncAsync(_link, v => v with { Folder = "Fritz" });
        var again = await tab.SyncAsync(_link);

        Assert.Equal("Fritz", again.Folder);
        Assert.Equal(named.VisitorId, again.VisitorId);
        Assert.Equal(0, _browser.Cookies);
    }

    [Fact]
    public void Sync_ForeignOrigin_UnknownTicket_OrOtherLinksTicket_SetsNoCookie()
    {
        var tickets = new PublicVisitorTicketStore();
        var browser = new FakeLinkBrowser(tickets, FakeLinkBrowser.NewCookie());
        string Issue() => tickets.Issue(new PublicVisitorTicket(_link, v => v));

        var foreign = browser.Post(PublicVisitorCookie.PathFor(_link), Issue(), origin: "https://evil.example");
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(foreign).StatusCode);
        Assert.IsType<BadRequestResult>(browser.Post(PublicVisitorCookie.PathFor(_link), "unknown"));
        Assert.IsType<BadRequestResult>(browser.Post(PublicVisitorCookie.PathFor(Guid.NewGuid()), Issue()));

        var once = Issue();
        Assert.IsType<NoContentResult>(browser.Post(PublicVisitorCookie.PathFor(_link), once));
        Assert.IsType<BadRequestResult>(browser.Post(PublicVisitorCookie.PathFor(_link), once));
        Assert.Equal(1, browser.Cookies);
    }

    [Fact]
    public void Read_ForgedCookie_OrCookieOfAnotherLink_IsIgnored()
    {
        var cookie = FakeLinkBrowser.NewCookie();
        var response = new DefaultHttpContext().Response;
        cookie.Append(response, new PublicVisitor(_link, Guid.NewGuid(), "Fritz"));
        var value = response.Headers.SetCookie.ToString().Split(';')[0].Split('=', 2)[1];

        PublicVisitor? Read(string raw, Guid link)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.Cookie = $"{PublicVisitorCookie.Name}={raw}";
            return cookie.Read(context.Request, link);
        }

        Assert.Equal("Fritz", Read(value, _link)!.Folder);
        Assert.Null(Read(value, Guid.NewGuid()));
        Assert.Null(Read("forged", _link));
    }

    [Fact]
    public async Task Uploads_AreRememberedNewestFirst_AndKeepTheRest()
    {
        await _browser.OpenTab().SyncAsync(_link, v => (v with { Folder = "Fritz" }).AddUploads(["a.txt"]));
        await _browser.OpenTab().SyncAsync(_link, v => v.AddUploads(["b.txt", "Fotos/\u00fc.jpg"]));

        var visitor = await _browser.OpenTab().SyncAsync(_link);

        Assert.Equal(["Fotos/\u00fc.jpg", "b.txt", "a.txt"], visitor.Uploads!);
        Assert.Equal("Fritz", visitor.Folder);
    }

    /// <summary>Browsers drop a cookie above 4 KB, and nginx refuses response headers above 4 KB in total.</summary>
    [Theory]
    [InlineData("a", 20)]
    [InlineData("\u00fc", 200)]
    [InlineData("\U0001F600", 60)]
    public async Task ManyUploads_KeepTheNewest_AndTheCookieSmall(string character, int length)
    {
        var stem = string.Concat(Enumerable.Repeat(character, length));
        var link = new ShareLink { Id = _link, PasswordHash = "hash" };
        var visitor = await _browser.OpenTab().SyncAsync(_link, v =>
            (v with { Folder = string.Concat(Enumerable.Repeat("\U0001F600", PublicUploadService.MaxVisitorNameLength / 2)) })
            .Unlock(link, DateTimeOffset.UtcNow)
            .AddUploads(Enumerable.Range(0, 500).Select(i => stem + i)));

        Assert.Equal(stem + "499", visitor.Uploads![0]);
        Assert.InRange(_browser.LastSetCookie.Length, 1, 3000);
    }

    [Fact]
    public void Unlock_EndsWithThePasswordAndAfterItsLifetime()
    {
        var now = DateTimeOffset.UtcNow;
        var link = new ShareLink { Id = _link, PasswordHash = "hash-1" };
        var visitor = new PublicVisitor(_link, Guid.NewGuid());
        Assert.False(visitor.HasUnlocked(link, now));

        visitor = visitor.Unlock(link, now);
        Assert.True(visitor.HasUnlocked(link, now));
        Assert.False(visitor.HasUnlocked(link, now + PublicVisitor.UnlockLifetime));

        link.PasswordHash = "hash-2";
        Assert.False(visitor.HasUnlocked(link, now));
    }
}
