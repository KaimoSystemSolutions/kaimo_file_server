using Kaimo_File_Server.Core.Services.Search;
using Xunit;

namespace Kaimo_File_Server.Search.Tests;

/// <summary>
/// The router's part of search exclusions: what the engine is asked to leave out, and how the
/// returned hits are marked (with "Show hidden") or dropped (without).
/// </summary>
public sealed class SearchHiddenFilterTests
{
    private static readonly SearchExclusionEntry OwnArchive =
        new(Guid.NewGuid(), Guid.NewGuid(), "Team", "archive", true, ForEveryone: false);

    private static readonly SearchExclusionEntry EveryoneSecret =
        new(Guid.NewGuid(), Guid.NewGuid(), "Team", "secret", true, ForEveryone: true);

    private static SearchExclusionSet Set(bool hideBin = true) => new([OwnArchive, EveryoneSecret], hideBin);

    private static FileDocument Hit(string path) => new()
    {
        Id = path, FileName = Path.GetFileName(path), ShareName = "Team", AbsolutePath = "/srv/" + path,
        SharePath = path, FileType = "txt"
    };

    [Fact]
    public void Default_search_pushes_every_entry_and_the_bin_down_to_the_engine()
    {
        var (includeBin, excluded) = SearchHiddenFilter.Plan(Set(), includeHidden: false, recycleScope: false);

        Assert.False(includeBin);
        Assert.Equal(2, excluded.Count);
    }

    [Fact]
    public void Show_hidden_asks_the_engine_for_everything()
    {
        var (includeBin, excluded) = SearchHiddenFilter.Plan(Set(), includeHidden: true, recycleScope: false);

        Assert.True(includeBin);
        Assert.Empty(excluded);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]   // the user removed the recycle-bin entry from their list
    [InlineData(true, true, true)]     // searching inside a recycle bin
    public void Recycle_bin_is_searched_when_the_user_opted_out_or_the_scope_is_a_bin(bool hideBin, bool recycleScope, bool expected)
        => Assert.Equal(expected, SearchHiddenFilter.Plan(Set(hideBin), includeHidden: false, recycleScope).IncludeRecycleBin);

    [Fact]
    public void Show_hidden_keeps_hidden_hits_and_marks_why()
    {
        var hits = SearchHiddenFilter.Apply(
            [Hit("a.txt"), Hit("archive/b.txt"), Hit("secret/c.txt"), Hit(".RECYCLE_BIN/d.txt")],
            Set(), includeHidden: true, recycleScope: false);

        Assert.Equal(
            new[] { SearchHiddenReason.None, SearchHiddenReason.Own, SearchHiddenReason.Everyone, SearchHiddenReason.RecycleBin },
            hits.Select(h => h.HiddenReason));
    }

    [Fact]
    public void Default_search_drops_whatever_the_engine_let_through()
    {
        var hits = SearchHiddenFilter.Apply(
            [Hit("a.txt"), Hit("archive/b.txt"), Hit("secret/c.txt"), Hit(".RECYCLE_BIN/d.txt")],
            Set(), includeHidden: false, recycleScope: false);

        Assert.Equal(new[] { "a.txt" }, hits.Select(h => h.SharePath));
    }

    [Fact]
    public void Inside_a_bin_scope_bin_hits_are_not_hidden()
    {
        var hits = SearchHiddenFilter.Apply(
            [Hit(".RECYCLE_BIN/d.txt")], Set(), includeHidden: false, recycleScope: true);

        Assert.Equal(SearchHiddenReason.None, Assert.Single(hits).HiddenReason);
    }
}
