using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Infrastructure.Repositories.Files;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Repositories.Files;

/// <summary>Stored search exclusions: per user and for everyone, following renames and deletes.</summary>
public sealed class SearchExclusionRepositoryTests : DatabaseTestBase
{
    private SearchExclusionRepository Repo => new(DbFactory);

    private static SearchExclusion Entry(Guid shareId, string path, Guid? userId, bool dir = true)
        => new() { ShareId = shareId, Path = path, UserId = userId, IsDirectory = dir, CreatedByUserId = userId };

    [Fact]
    public async Task Set_for_a_user_holds_own_and_everyone_entries_with_share_names_but_not_other_users()
    {
        var anna = SeedUser("anna");
        var ben = SeedUser("ben");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "anna-only", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "ben-only", ben.Id));
        await Repo.AddAsync(Entry(share.Id, "all", null));

        var set = await Repo.GetSetForUserAsync(anna.Id);

        Assert.Equal(new[] { "all", "anna-only" }, set.Entries.Select(e => e.Path).Order());
        Assert.All(set.Entries, e => Assert.Equal("Team", e.ShareName));
        Assert.True(set.Entries.Single(e => e.Path == "all").ForEveryone);
        Assert.True(set.HideRecycleBin);
    }

    [Fact]
    public async Task Add_is_idempotent_per_user_and_path()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("Team");

        Assert.True(await Repo.AddAsync(Entry(share.Id, "a/b", anna.Id)));
        Assert.False(await Repo.AddAsync(Entry(share.Id, "a/b", anna.Id)));
        Assert.True(await Repo.AddAsync(Entry(share.Id, "a/b", null)));
        Assert.False(await Repo.AddAsync(Entry(share.Id, "a/b", null)));

        Assert.Single(await Repo.ListOwnAsync(anna.Id));
        Assert.Single(await Repo.ListForEveryoneAsync());
        Assert.Equal(1, await Repo.CountOwnAsync(anna.Id));
    }

    [Fact]
    public async Task Remove_takes_only_the_matching_owner()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "a", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "a", null));

        Assert.True(await Repo.RemoveAsync(share.Id, "a", anna.Id));
        Assert.False(await Repo.RemoveAsync(share.Id, "a", anna.Id));

        Assert.Empty(await Repo.ListOwnAsync(anna.Id));
        Assert.Single(await Repo.ListForEveryoneAsync());
    }

    [Fact]
    public async Task Covering_lists_entries_on_the_path_and_its_ancestors_for_the_user_and_everyone()
    {
        var anna = SeedUser("anna");
        var ben = SeedUser("ben");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "a", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "a/b/c.txt", null, dir: false));
        await Repo.AddAsync(Entry(share.Id, "a/b", ben.Id));
        await Repo.AddAsync(Entry(share.Id, "a/bc", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "", null));

        var covering = await Repo.ListCoveringAsync(anna.Id, share.Id, "a/b/c.txt");

        Assert.Equal(new[] { "", "a", "a/b/c.txt" }, covering.Select(e => e.Path).Order());
    }

    [Fact]
    public async Task Covering_ignores_case_like_the_search_does()
    {
        // The search hides "projekt/plan.txt" when "Projekt" is hidden (case-insensitive), so the
        // Properties dialog must report that entry too, or the item is hidden with no visible cause.
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "Projekt", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "ARCHIV/Plan.TXT", null, dir: false));

        Assert.Equal(new[] { "Projekt" },
            (await Repo.ListCoveringAsync(anna.Id, share.Id, "projekt/plan.txt")).Select(e => e.Path));
        Assert.Equal(new[] { "ARCHIV/Plan.TXT" },
            (await Repo.ListCoveringAsync(anna.Id, share.Id, "archiv/plan.txt")).Select(e => e.Path));
    }

    [Fact]
    public async Task Database_rejects_a_duplicate_that_slips_past_the_check()
    {
        // Two simultaneous "hide" clicks both pass AddAsync's AnyAsync check; only a unique index
        // stops the second insert. NULL ("everyone") must count as one owner, too.
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "a", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "a", null));

        foreach (var owner in new Guid?[] { anna.Id, null })
        {
            await using var db = NewContext();
            db.SearchExclusions.Add(Entry(share.Id, "a", owner));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task Same_path_stays_allowed_for_different_owners_and_shares()
    {
        var anna = SeedUser("anna");
        var ben = SeedUser("ben");
        var share = SeedShare("Team");
        var other = SeedShare("Other");

        Assert.True(await Repo.AddAsync(Entry(share.Id, "a", anna.Id)));
        Assert.True(await Repo.AddAsync(Entry(share.Id, "a", ben.Id)));
        Assert.True(await Repo.AddAsync(Entry(share.Id, "a", null)));
        Assert.True(await Repo.AddAsync(Entry(other.Id, "a", null)));
        Assert.True(await Repo.AddAsync(Entry(other.Id, "a", anna.Id)));
    }

    [Fact]
    public async Task Rename_moves_the_entry_and_everything_below_but_not_siblings()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        var other = SeedShare("Other");
        await Repo.AddAsync(Entry(share.Id, "old", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "old/inner/x.txt", null, dir: false));
        await Repo.AddAsync(Entry(share.Id, "older", anna.Id));
        await Repo.AddAsync(Entry(other.Id, "old", anna.Id));

        await Repo.RenamePathAsync(share.Id, "old", "new/place");

        await using var db = NewContext();
        var paths = await db.SearchExclusions.Where(e => e.ShareId == share.Id).Select(e => e.Path).ToListAsync();
        Assert.Equal(new[] { "new/place", "new/place/inner/x.txt", "older" }, paths.Order());
        Assert.Equal("old", (await db.SearchExclusions.SingleAsync(e => e.ShareId == other.Id)).Path);
    }

    [Fact]
    public async Task Rename_onto_an_existing_entry_of_the_same_owner_keeps_one()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "a", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "b", anna.Id));

        await Repo.RenamePathAsync(share.Id, "a", "b");

        Assert.Equal(new[] { "b" }, (await Repo.ListOwnAsync(anna.Id)).Select(e => e.Path));
    }

    [Fact]
    public async Task Delete_drops_the_entry_and_everything_below()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        await Repo.AddAsync(Entry(share.Id, "gone", anna.Id));
        await Repo.AddAsync(Entry(share.Id, "gone/x.txt", null, dir: false));
        await Repo.AddAsync(Entry(share.Id, "gonealong", anna.Id));

        await Repo.DeletePathAsync(share.Id, "gone");

        Assert.Equal(new[] { "gonealong" }, (await Repo.ListOwnAsync(anna.Id)).Select(e => e.Path));
        Assert.Empty(await Repo.ListForEveryoneAsync());
    }

    [Fact]
    public async Task Recycle_bin_flag_defaults_to_hidden_and_is_stored_per_user()
    {
        var anna = SeedUser("anna");
        var ben = SeedUser("ben");

        await Repo.SetHidesRecycleBinAsync(anna.Id, false);

        Assert.False(await Repo.GetHidesRecycleBinAsync(anna.Id));
        Assert.False((await Repo.GetSetForUserAsync(anna.Id)).HideRecycleBin);
        Assert.True(await Repo.GetHidesRecycleBinAsync(ben.Id));
    }

    [Fact]
    public async Task Deleting_the_share_or_the_user_removes_their_entries()
    {
        var anna = SeedUser("anna");
        var share = SeedShare("Team");
        var kept = SeedShare("Kept");
        await Repo.AddAsync(Entry(share.Id, "a", null));
        await Repo.AddAsync(Entry(kept.Id, "a", anna.Id));
        await Repo.AddAsync(Entry(kept.Id, "b", null));

        await ShareRepo().DeleteAsync(share.Id);
        await UserRepo().DeleteAsync(anna.Id);

        await using var db = NewContext();
        Assert.Equal(new[] { "b" }, await db.SearchExclusions.Select(e => e.Path).ToListAsync());
    }
}
