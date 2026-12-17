using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.Search;

/// <summary>Which hits a user's search hides by default, and why.</summary>
public sealed class SearchExclusionSetTests
{
    private static SearchExclusionEntry Own(string share, string path, bool dir = true)
        => new(Guid.NewGuid(), Guid.NewGuid(), share, path, dir, ForEveryone: false);

    private static SearchExclusionEntry Everyone(string share, string path, bool dir = true)
        => new(Guid.NewGuid(), Guid.NewGuid(), share, path, dir, ForEveryone: true);

    private static SearchExclusionSet Set(bool hideBin = true, params SearchExclusionEntry[] entries)
        => new(entries, hideBin);

    [Theory]
    [InlineData("projects/old", SearchHiddenReason.Own)]
    [InlineData("projects/old/a.txt", SearchHiddenReason.Own)]
    [InlineData("Projects/OLD/deep/b.txt", SearchHiddenReason.Own)]
    [InlineData("projects/older/a.txt", SearchHiddenReason.None)]
    [InlineData("projects", SearchHiddenReason.None)]
    public void Folder_entry_covers_itself_and_below_but_no_sibling_prefix(string path, SearchHiddenReason expected)
        => Assert.Equal(expected, Set(true, Own("Team", "projects/old")).Classify("Team", path));

    [Fact]
    public void File_entry_covers_only_that_file()
    {
        var set = Set(true, Own("Team", "docs/report.pdf", dir: false));

        Assert.Equal(SearchHiddenReason.Own, set.Classify("Team", "docs/report.pdf"));
        Assert.Equal(SearchHiddenReason.None, set.Classify("Team", "docs/report.pdf.bak"));
    }

    [Fact]
    public void Entry_matches_only_its_own_share()
        => Assert.Equal(SearchHiddenReason.None, Set(true, Own("Team", "a")).Classify("Sales", "a/b.txt"));

    [Fact]
    public void Empty_path_hides_the_whole_share()
        => Assert.Equal(SearchHiddenReason.Everyone, Set(true, Everyone("Team", "")).Classify("Team", "x/y.txt"));

    [Fact]
    public void Everyone_wins_over_own_and_both_over_the_recycle_bin()
    {
        var set = Set(true, Own("Team", ".RECYCLE_BIN"), Everyone("Team", ".RECYCLE_BIN/old"));

        Assert.Equal(SearchHiddenReason.Everyone, set.Classify("Team", ".RECYCLE_BIN/old/a.txt"));
        Assert.Equal(SearchHiddenReason.Own, set.Classify("Team", ".RECYCLE_BIN/b.txt"));
    }

    [Theory]
    [InlineData(true, ".RECYCLE_BIN/a.txt", SearchHiddenReason.RecycleBin)]
    [InlineData(true, "uid/.recycle_bin/a.txt", SearchHiddenReason.RecycleBin)]
    [InlineData(true, "docs/RECYCLE_BIN_notes/a.txt", SearchHiddenReason.None)]
    [InlineData(false, ".RECYCLE_BIN/a.txt", SearchHiddenReason.None)]
    public void Recycle_bin_is_hidden_unless_the_user_opted_out(bool hideBin, string path, SearchHiddenReason expected)
        => Assert.Equal(expected, Set(hideBin).Classify("Team", path));

    [Fact]
    public void Scope_keeps_only_the_scoped_share()
    {
        var set = Set(true, Own("Team", "a"), Own("Sales", "b")).ForScope("team", null);

        Assert.Equal(new[] { "a" }, set.Entries.Select(e => e.Path));
    }

    [Fact]
    public void Scope_inside_a_hidden_folder_drops_that_entry()
    {
        var set = Set(true, Own("Team", "archive"), Own("Team", "archive/2020/secret"), Everyone("Team", "other"))
            .ForScope("Team", "archive/2020");

        // The entry covering the scope is gone; a narrower one inside the scope still applies.
        Assert.Equal(new[] { "archive/2020/secret", "other" }, set.Entries.Select(e => e.Path).Order());
    }

    [Fact]
    public void Scope_on_a_hidden_share_drops_the_share_entry()
        => Assert.Empty(Set(true, Everyone("Team", "")).ForScope("Team", "").Entries);

    [Fact]
    public void No_share_scope_keeps_every_entry_and_the_bin_flag()
    {
        var set = Set(false, Own("Team", "a"), Own("Sales", "b"));
        var scoped = set.ForScope(null, null);

        Assert.Equal(2, scoped.Entries.Count);
        Assert.False(scoped.HideRecycleBin);
    }
}
