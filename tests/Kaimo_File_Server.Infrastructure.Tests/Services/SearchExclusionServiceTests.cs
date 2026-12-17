using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Infrastructure.Repositories.Files;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Services;

/// <summary>
/// Hiding from search: anyone for themself, for everyone only with ManageSearchExclusions on the
/// share; a user cannot lift an administrator's entry.
/// </summary>
public sealed class SearchExclusionServiceTests : DatabaseTestBase
{
    private readonly Mock<IManagementAuthService> _auth = new();

    private SearchExclusionService Service => new(new SearchExclusionRepository(DbFactory), ShareRepo(), _auth.Object);

    private void AllowShare(Guid shareId)
        => _auth.Setup(a => a.CanManageShareAsync(It.IsAny<UserContext>(), shareId, ManagementPermission.ManageSearchExclusions))
            .ReturnsAsync(true);

    [Fact]
    public async Task User_hides_and_shows_for_themself()
    {
        var anna = ContextFor(SeedUser("anna"));
        var share = SeedShare("Team");

        Assert.Equal(SearchExclusionResult.Ok, await Service.SetHiddenForMeAsync(anna, share.Id, "/docs/old/", true, true));
        Assert.Equal(SearchExclusionResult.Unchanged, await Service.SetHiddenForMeAsync(anna, share.Id, "docs/old", true, true));

        var state = await Service.GetStateAsync(anna, share.Id, "docs/old");
        Assert.True(state.HiddenForMe);
        Assert.False(state.OwnLocked);
        Assert.Equal("docs/old", Assert.Single(await Service.ListOwnAsync(anna)).Path);

        Assert.Equal(SearchExclusionResult.Ok, await Service.SetHiddenForMeAsync(anna, share.Id, "docs/old", true, false));
        Assert.Empty(await Service.ListOwnAsync(anna));
    }

    [Fact]
    public async Task Item_below_a_hidden_folder_reports_the_folder_and_is_locked()
    {
        var anna = ContextFor(SeedUser("anna"));
        var share = SeedShare("Team");
        await Service.SetHiddenForMeAsync(anna, share.Id, "docs", true, true);

        var state = await Service.GetStateAsync(anna, share.Id, "docs/a/b.txt");

        Assert.False(state.HiddenForMe);
        Assert.Equal("docs", state.HiddenForMeVia);
        Assert.True(state.OwnLocked);
    }

    [Fact]
    public async Task Hiding_for_everyone_needs_the_permission_for_that_share()
    {
        var admin = ContextFor(SeedUser("admin"));
        var team = SeedShare("Team");
        var sales = SeedShare("Sales");
        AllowShare(team.Id);

        Assert.Equal(SearchExclusionResult.Ok, await Service.SetHiddenForEveryoneAsync(admin, team.Id, "x", true, true));
        Assert.Equal(SearchExclusionResult.Forbidden, await Service.SetHiddenForEveryoneAsync(admin, sales.Id, "x", true, true));

        var state = await Service.GetStateAsync(admin, team.Id, "x");
        Assert.True(state.HiddenForEveryone);
        Assert.True(state.CanManageEveryone);
        Assert.False((await Service.GetStateAsync(admin, sales.Id, "x")).CanManageEveryone);
    }

    [Fact]
    public async Task User_without_permission_sees_the_admin_entry_locked_and_cannot_lift_it()
    {
        var admin = ContextFor(SeedUser("admin"));
        var anna = ContextFor(SeedUser("anna"));
        var share = SeedShare("Team");
        AllowShare(share.Id);
        await Service.SetHiddenForEveryoneAsync(admin, share.Id, "secret", true, true);
        _auth.Reset();

        var state = await Service.GetStateAsync(anna, share.Id, "secret/file.txt");
        Assert.Equal("secret", state.HiddenForEveryoneVia);
        Assert.True(state.OwnLocked);
        Assert.True(state.EveryoneLocked);
        Assert.False(state.CanManageEveryone);

        Assert.Equal(SearchExclusionResult.Forbidden, await Service.SetHiddenForEveryoneAsync(anna, share.Id, "secret", true, false));
        // Removing an own entry never touches the administrator's.
        Assert.Equal(SearchExclusionResult.Unchanged, await Service.SetHiddenForMeAsync(anna, share.Id, "secret", true, false));
        Assert.Single(await new SearchExclusionRepository(DbFactory).ListForEveryoneAsync());
    }

    [Fact]
    public async Task Admin_list_shows_only_shares_in_scope()
    {
        var admin = ContextFor(SeedUser("admin"));
        var team = SeedShare("Team");
        var sales = SeedShare("Sales");
        AllowShare(team.Id);
        AllowShare(sales.Id);
        await Service.SetHiddenForEveryoneAsync(admin, team.Id, "a", true, true);
        await Service.SetHiddenForEveryoneAsync(admin, sales.Id, "b", true, true);
        _auth.Setup(a => a.GetAuthorizedShareIdsAsync(admin, ManagementPermission.ManageSearchExclusions))
            .ReturnsAsync(AuthorizedScopeResult.LimitedTo([team.Id]));

        var list = await Service.ListForEveryoneAsync(admin);

        var entry = Assert.Single(list);
        Assert.Equal("Team", entry.ShareName);
        Assert.Equal("a", entry.Path);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/../../b")]
    public async Task Invalid_paths_and_unknown_shares_are_rejected(string path)
    {
        var anna = ContextFor(SeedUser("anna"));
        var share = SeedShare("Team");

        Assert.Equal(SearchExclusionResult.NotFound, await Service.SetHiddenForMeAsync(anna, share.Id, path, true, true));
        Assert.Equal(SearchExclusionResult.NotFound, await Service.SetHiddenForMeAsync(anna, Guid.NewGuid(), "a", true, true));
    }

    [Fact]
    public async Task Own_entries_are_capped()
    {
        var anna = ContextFor(SeedUser("anna"));
        var share = SeedShare("Team");
        var repo = new SearchExclusionRepository(DbFactory);
        for (int i = 0; i < SearchExclusionService.MaxOwnEntries; i++)
            await repo.AddAsync(new() { ShareId = share.Id, Path = "f" + i, UserId = anna.User.Id });

        Assert.Equal(SearchExclusionResult.LimitReached, await Service.SetHiddenForMeAsync(anna, share.Id, "one-more", true, true));
    }

    [Fact]
    public async Task Recycle_bin_flag_round_trips()
    {
        var anna = ContextFor(SeedUser("anna"));

        Assert.True(await Service.GetHidesRecycleBinAsync(anna));
        await Service.SetHidesRecycleBinAsync(anna, false);
        Assert.False(await Service.GetHidesRecycleBinAsync(anna));
    }
}
