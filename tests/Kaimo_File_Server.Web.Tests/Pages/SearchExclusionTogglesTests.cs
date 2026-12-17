using System.Security.Claims;
using Bunit;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.components;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>Properties dialog → "Search": own toggle, admin toggle, locked states.</summary>
public sealed class SearchExclusionTogglesTests
{
    private static readonly UserContext Anna = new(new User(Guid.NewGuid(), "Anna", "anna", "h", "nt"), [], [], []);
    private static readonly Guid Share = Guid.NewGuid();
    private readonly Mock<ISearchExclusionService> _service = new();

    private IRenderedComponent<SearchExclusionToggles> Render(BunitContext ctx, SearchExclusionState state)
    {
        _service.Setup(s => s.GetStateAsync(Anna, Share, "a/b", default)).ReturnsAsync(state);
        var auth = new Mock<AuthenticationStateProvider>();
        auth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "anna")], "test"))));
        var users = new Mock<IUserContextFactory>();
        users.Setup(u => u.CreateByUsernameAsync("anna")).ReturnsAsync(Anna);
        ctx.Services.AddSingleton(_service.Object);
        ctx.Services.AddSingleton(users.Object);
        ctx.Services.AddSingleton(auth.Object);
        ctx.Services.AddSingleton(new ToastService());
        return ctx.Render<SearchExclusionToggles>(p => p
            .Add(c => c.ShareId, Share).Add(c => c.Path, "a/b").Add(c => c.IsDirectory, true));
    }

    [Fact]
    public void Normal_user_sees_only_the_own_toggle()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new SearchExclusionState(false, null, false, null, CanManageEveryone: false));

        var box = Assert.Single(cut.FindAll("input[type=checkbox]"));
        Assert.False(box.HasAttribute("checked"));
        Assert.False(box.HasAttribute("disabled"));
    }

    [Fact]
    public void Admin_exclusion_locks_the_own_toggle_on_with_a_hint()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new SearchExclusionState(false, null, true, null, CanManageEveryone: false));

        var box = Assert.Single(cut.FindAll("input[type=checkbox]"));
        Assert.True(box.HasAttribute("checked"));
        Assert.True(box.HasAttribute("disabled"));
        Assert.Contains(Resources.Web_Properties_HiddenByAdmin, cut.Markup);
    }

    [Fact]
    public void Hidden_parent_folder_locks_the_toggle_and_names_the_folder()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, new SearchExclusionState(false, "a", false, null, CanManageEveryone: false));

        Assert.True(cut.Find("input[type=checkbox]").HasAttribute("disabled"));
        Assert.Contains(string.Format(Resources.Web_Properties_HiddenVia, "a"), cut.Markup);
    }

    [Fact]
    public void Permission_adds_the_everyone_toggle_which_saves_at_once()
    {
        using var ctx = new BunitContext();
        _service.Setup(s => s.SetHiddenForEveryoneAsync(Anna, Share, "a/b", true, true, default))
            .ReturnsAsync(SearchExclusionResult.Ok);
        var cut = Render(ctx, new SearchExclusionState(false, null, false, null, CanManageEveryone: true));

        var boxes = cut.FindAll("input[type=checkbox]");
        Assert.Equal(2, boxes.Count);
        boxes[1].Change(true);

        _service.Verify(s => s.SetHiddenForEveryoneAsync(Anna, Share, "a/b", true, true, default), Times.Once);
    }

    [Fact]
    public void Refused_change_switches_the_toggle_back()
    {
        // Blazor only patches the DOM where the render tree changed. If the rendered value stays
        // "off" before and after a refused click, the browser keeps showing the click ("on").
        // So the toggle renders the clicked value while saving and the stored value after it.
        using var ctx = new BunitContext();
        var save = new TaskCompletionSource<SearchExclusionResult>();
        _service.Setup(s => s.SetHiddenForMeAsync(Anna, Share, "a/b", true, true, default)).Returns(save.Task);
        var cut = Render(ctx, new SearchExclusionState(false, null, false, null, CanManageEveryone: false));

        cut.Find("input[type=checkbox]").Change(true);
        cut.WaitForAssertion(() => Assert.True(cut.Find("input[type=checkbox]").HasAttribute("checked")));

        save.SetResult(SearchExclusionResult.LimitReached);
        cut.WaitForAssertion(() => Assert.False(cut.Find("input[type=checkbox]").HasAttribute("checked")));
    }
}
