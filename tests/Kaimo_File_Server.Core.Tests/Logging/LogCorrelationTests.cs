using Kaimo_File_Server.Core.Logging;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Logging;

public sealed class LogCorrelationTests
{
    private static readonly Guid SyncId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ConnectionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid RunId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void For_stores_id_and_trimmed_name_under_the_object_type()
    {
        var correlation = LogCorrelation.For(LogCorrelation.Sync, SyncId, "  Office NAS ");

        Assert.Equal("11111111-1111-1111-1111-111111111111", correlation.Values[LogCorrelation.Sync]);
        Assert.Equal("Office NAS", correlation.Values[LogCorrelation.NameKey(LogCorrelation.Sync)]);
    }

    [Fact]
    public void For_without_name_stores_only_the_id()
    {
        var correlation = LogCorrelation.For(LogCorrelation.BackupRepository, SyncId, " ");

        Assert.Single(correlation.Values);
    }

    [Fact]
    public void And_and_WithRun_return_new_instances_and_leave_the_original_unchanged()
    {
        var sync = LogCorrelation.For(LogCorrelation.Sync, SyncId, "Office NAS");

        var full = sync.And(LogCorrelation.Connection, ConnectionId, "B2").WithRun(RunId, "push");

        Assert.Equal(2, sync.Values.Count);
        Assert.Equal("22222222-2222-2222-2222-222222222222", full.Values[LogCorrelation.Connection]);
        Assert.Equal("B2", full.Values[LogCorrelation.NameKey(LogCorrelation.Connection)]);
        Assert.Equal("33333333-3333-3333-3333-333333333333", full.Values[LogCorrelation.Run]);
        Assert.Equal("push", full.Values[LogCorrelation.Operation]);
    }

    [Fact]
    public void ToString_lists_all_pairs_for_providers_that_print_scopes_as_text()
    {
        var text = LogCorrelation.For(LogCorrelation.Sync, SyncId, "Office NAS").WithRun(RunId).ToString();

        Assert.Equal(
            "sync=11111111-1111-1111-1111-111111111111 sync.name=Office NAS run=33333333-3333-3333-3333-333333333333",
            text);
    }
}
