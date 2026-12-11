using Kaimo_File_Server.Web.Services.Ui;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>
/// Settings tabs with a save banner compare their working copy with the state last loaded or
/// saved: the banner shows only while they differ, and Discard restores the stored values.
/// </summary>
public sealed class FormBaselineTests
{
    private sealed class Policy
    {
        public int MinLength { get; set; } = 8;
        public List<string> Words { get; set; } = ["a"];
    }

    private string _name = "x";
    private Policy _policy = new();

    private FormBaseline<(string Name, Policy Policy)> Create()
        => new(() => (_name, _policy), v => (_name, _policy) = v);

    [Fact]
    public void BeforeMarkSaved_IsNeverDirty()
    {
        var baseline = Create();
        _name = "changed";

        Assert.False(baseline.IsDirty);
    }

    [Fact]
    public void Edit_MakesItDirty_AndEditingBack_Clears()
    {
        var baseline = Create();
        baseline.MarkSaved();

        _name = "y";
        Assert.True(baseline.IsDirty);

        _name = "x";
        Assert.False(baseline.IsDirty);
    }

    [Fact]
    public void NestedObjectEdit_IsDetected()
    {
        var baseline = Create();
        baseline.MarkSaved();

        _policy.Words.Add("b");

        Assert.True(baseline.IsDirty);
    }

    [Fact]
    public void Discard_RestoresADeepCopy_OfTheStoredValues()
    {
        var baseline = Create();
        baseline.MarkSaved();
        _name = "y";
        _policy.MinLength = 20;
        _policy.Words.Add("b");

        baseline.Discard();

        Assert.False(baseline.IsDirty);
        Assert.Equal("x", _name);
        Assert.Equal(8, _policy.MinLength);
        Assert.Equal(["a"], _policy.Words);

        // A second edit after Discard must not reach into the baseline.
        _policy.Words.Add("c");
        Assert.True(baseline.IsDirty);
    }

    [Fact]
    public void MarkSaved_TakesTheCurrentValues_AsTheNewBaseline()
    {
        var baseline = Create();
        baseline.MarkSaved();
        _name = "y";

        baseline.MarkSaved();

        Assert.False(baseline.IsDirty);
    }

    // ── Per-field marks (yellow = changed, red = a switch turned off) ──

    private sealed record Switches(bool Enabled, int Limit)
    {
        // Derived state must never count as a switch somebody turned off.
        public bool IsUsable => Limit > 0;
    }

    private Switches _switches = new(true, 5);

    private FormBaseline<(Switches S, List<string> Names)> CreateSwitches()
    {
        var baseline = new FormBaseline<(Switches S, List<string> Names)>(
            () => (_switches, _policy.Words), v => (_switches, _policy.Words) = v);
        baseline.MarkSaved();
        return baseline;
    }

    [Fact]
    public void Mark_NamesOnlyTheChangedField()
    {
        var baseline = CreateSwitches();

        _switches = _switches with { Limit = 6 };

        Assert.Equal(ChangeMark.Changed, baseline.Mark(v => v.S.Limit));
        Assert.Equal(ChangeMark.None, baseline.Mark(v => v.S.Enabled));
        Assert.Equal(ChangeMark.None, baseline.Mark(v => v.Names));
        Assert.False(baseline.HasSwitchedOff);
    }

    [Fact]
    public void Mark_ComparesListsByContent()
    {
        var baseline = CreateSwitches();

        _policy.Words = ["a"];
        Assert.Equal(ChangeMark.None, baseline.Mark(v => v.Names));

        _policy.Words.Add("b");
        Assert.Equal(ChangeMark.Changed, baseline.Mark(v => v.Names));
    }

    [Fact]
    public void SwitchTurnedOff_IsMarkedOff_TurnedOn_IsMarkedChanged()
    {
        var baseline = CreateSwitches();
        _switches = _switches with { Enabled = false };

        Assert.Equal(ChangeMark.Off, baseline.Mark(v => v.S.Enabled));
        Assert.True(baseline.HasSwitchedOff);

        baseline.MarkSaved();
        Assert.False(baseline.HasSwitchedOff);

        _switches = _switches with { Enabled = true };
        Assert.Equal(ChangeMark.Changed, baseline.Mark(v => v.S.Enabled));
        Assert.False(baseline.HasSwitchedOff);
    }

    [Fact]
    public void HasSwitchedOff_IgnoresDerivedProperties()
    {
        var baseline = CreateSwitches();

        _switches = _switches with { Limit = 0 };

        Assert.True(baseline.IsDirty);
        Assert.False(baseline.HasSwitchedOff);
    }

    [Fact]
    public void BeforeMarkSaved_NothingIsMarked()
    {
        var baseline = Create();
        _name = "changed";

        Assert.Equal(ChangeMark.None, baseline.Mark(v => v.Name));
        Assert.False(baseline.HasSwitchedOff);
    }

    [Fact]
    public void Rebase_TakesNewStoredValues_ButKeepsAnUnsavedEdit()
    {
        var baseline = Create();
        baseline.MarkSaved();

        baseline.Rebase(() => _name = "stored elsewhere");
        Assert.Equal("stored elsewhere", _name);
        Assert.False(baseline.IsDirty);

        _name = "my edit";
        baseline.Rebase(() => _name = "stored again");
        Assert.Equal("my edit", _name);
        Assert.True(baseline.IsDirty);

        baseline.Discard();
        Assert.Equal("stored again", _name);
    }
}
