using Kaimo_File_Server.Core.Domain.Auditing;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Domain;

/// <summary>
/// Names and paths in an audit entry come from clients. One value PostgreSQL refuses would fail
/// the whole batch it is stored with, so an entry must be storable whatever it is given.
/// </summary>
public sealed class AuditEntryTests
{
    [Fact]
    public void LongValues_AreCutToTheirColumns()
    {
        var entry = new AuditEntry
        {
            ActorName = new string('a', 5000),
            TargetId = new string('b', 5000),
            TargetName = new string('c', 5000),
            Before = new string('d', 5000),
            After = new string('e', 5000),
        };

        Assert.Equal(AuditEntry.MaxActorNameLength, entry.ActorName.Length);
        Assert.Equal(AuditEntry.MaxTargetIdLength, entry.TargetId.Length);
        Assert.Equal(AuditEntry.MaxTargetNameLength, entry.TargetName.Length);
        Assert.Equal(AuditEntry.MaxValueLength, entry.Before.Length);
        Assert.Equal(AuditEntry.MaxValueLength, entry.After.Length);
    }

    [Fact]
    public void NulAndUnpairedSurrogates_AreReplaced()
    {
        var entry = new AuditEntry { TargetName = "a\0b\uD83Dc" };

        Assert.Equal("a\uFFFDb\uFFFDc", entry.TargetName);
    }

    [Fact]
    public void Cutting_NeverLeavesHalfACharacter()
    {
        var entry = new AuditEntry { TargetName = new string('x', AuditEntry.MaxTargetNameLength - 1) + "\U0001F600" };

        Assert.EndsWith("x\uFFFD", entry.TargetName);
        Assert.Equal(AuditEntry.MaxTargetNameLength, entry.TargetName.Length);
    }

    [Fact]
    public void OrdinaryText_IsKeptAsIs()
    {
        var entry = new AuditEntry { ActorName = "Jörg 😀", Before = null };

        Assert.Equal("Jörg 😀", entry.ActorName);
        Assert.Null(entry.Before);
        Assert.Equal(DateTimeKind.Utc, entry.AtUtc.Kind);
    }
}
