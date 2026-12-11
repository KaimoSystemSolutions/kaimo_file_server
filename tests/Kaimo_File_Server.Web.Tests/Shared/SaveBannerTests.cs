using Bunit;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Shared;

/// <summary>
/// The save banner of the settings tabs: it shows up only while something differs from the
/// stored state, collects every warning into one confirmation at Save, and lets the page ask
/// about unsaved changes before the user leaves the tab.
/// </summary>
public sealed class SaveBannerTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private int _saves;
    private int _discards;

    public SaveBannerTests() => _ctx.JSInterop.Mode = JSRuntimeMode.Loose;

    public void Dispose() => _ctx.Dispose();

    private IRenderedComponent<SaveBanner> Render(bool dirty = true, string? summary = "2 changes",
        IReadOnlyList<string>? warnings = null, string? invalid = null, bool offLegend = false,
        UnsavedChangesGuard? guard = null)
    {
        void Params(ComponentParameterCollectionBuilder<SaveBanner> p) => p
            .Add(b => b.Dirty, dirty)
            .Add(b => b.Summary, summary)
            .Add(b => b.InvalidText, invalid)
            .Add(b => b.ShowOffLegend, offLegend)
            .Add(b => b.Warnings, warnings is null ? null : () => warnings)
            .Add(b => b.OnSave, () => _saves++)
            .Add(b => b.OnDiscard, () => _discards++);

        if (guard is null) return _ctx.Render<SaveBanner>(Params);
        var host = _ctx.Render<CascadingValue<UnsavedChangesGuard>>(c => c
            .Add(v => v.Value, guard)
            .Add(v => v.IsFixed, true)
            .AddChildContent<SaveBanner>(Params));
        return host.FindComponent<SaveBanner>();
    }

    [Fact]
    public void Clean_IsHiddenAndInert()
    {
        var cut = Render(dirty: false);

        var dock = cut.Find(".save-banner-dock");
        Assert.DoesNotContain("save-banner-dock--visible", dock.ClassName);
        Assert.True(dock.HasAttribute("inert"));
    }

    [Fact]
    public void Dirty_IsShown_WithTheChangeSummary()
    {
        var cut = Render();

        var dock = cut.Find(".save-banner-dock");
        Assert.Contains("save-banner-dock--visible", dock.ClassName);
        Assert.False(dock.HasAttribute("inert"));
        Assert.Contains("2 changes", cut.Find(".save-banner__state").TextContent);
        Assert.Single(cut.FindAll(".save-banner__state .change-dot--changed"));
    }

    [Fact]
    public void OffLegend_ExplainsTheRedMark_OnlyWhenAsked()
    {
        Assert.Empty(Render().FindAll(".change-dot--off"));

        var cut = Render(offLegend: true);

        Assert.Single(cut.FindAll(".change-dot--off"));
        Assert.Contains(Resources.ResourceManager.GetString("Web_SaveBanner_LegendOff")!, cut.Markup);
    }

    [Fact]
    public void Save_WithoutWarnings_SavesAtOnce()
    {
        var cut = Render();

        cut.Find(".save-banner__save").Click();

        Assert.Equal(1, _saves);
        Assert.Empty(cut.FindAll(".modal-dialog"));
    }

    [Fact]
    public void Save_WithWarnings_ListsThemFirst_AndSavesOnConfirm()
    {
        var cut = Render(warnings: ["SMB is switched off", "Alice loses WebDAV"]);

        cut.Find(".save-banner__save").Click();

        Assert.Equal(0, _saves);
        var items = cut.FindAll(".modal-dialog li").Select(li => li.TextContent.Trim()).ToList();
        Assert.Equal(["SMB is switched off", "Alice loses WebDAV"], items);

        cut.Find(".modal-dialog .btn-danger").Click();

        Assert.Equal(1, _saves);
        Assert.Empty(cut.FindAll(".modal-dialog"));
    }

    [Fact]
    public void Save_WithWarnings_Cancel_SavesNothing()
    {
        var cut = Render(warnings: ["SMB is switched off"]);

        cut.Find(".save-banner__save").Click();
        cut.Find(".modal-dialog .btn-secondary").Click();

        Assert.Equal(0, _saves);
        Assert.Empty(cut.FindAll(".modal-dialog"));
    }

    [Fact]
    public void Discard_IsForwarded()
    {
        var cut = Render();

        cut.Find(".save-banner__discard").Click();

        Assert.Equal(1, _discards);
    }

    [Fact]
    public void Invalid_ShowsTheProblem_AndBlocksSaving()
    {
        var cut = Render(invalid: "Min is newer than max");

        Assert.Contains("Min is newer than max", cut.Find(".save-banner__error").TextContent);
        Assert.True(cut.Find(".save-banner__save").HasAttribute("disabled"));
        Assert.False(cut.Find(".save-banner__discard").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Guard_SeesTheActiveBanner_AndCanSaveOrDiscard()
    {
        var guard = new UnsavedChangesGuard();
        var cut = Render(guard: guard, warnings: ["W"]);

        Assert.True(guard.IsDirty);
        Assert.True(guard.CanSave);
        Assert.Equal(["W"], guard.Warnings);

        await cut.InvokeAsync(guard.SaveAsync);
        await cut.InvokeAsync(guard.DiscardAsync);

        Assert.Equal(1, _saves);
        Assert.Equal(1, _discards);
    }

    [Fact]
    public void Guard_IsReleased_WhenTheBannerGoes()
    {
        var guard = new UnsavedChangesGuard();
        Render(guard: guard);

        _ctx.Dispose();

        Assert.False(guard.IsDirty);
    }

    [Fact]
    public void Guard_CleanBanner_IsNotDirty()
    {
        var guard = new UnsavedChangesGuard();
        Render(dirty: false, guard: guard);

        Assert.False(guard.IsDirty);
    }

    [Theory]
    [InlineData("Web_SaveBanner_Label")]
    [InlineData("Web_SaveBanner_Unsaved")]
    [InlineData("Web_SaveBanner_UnsavedCount")]
    [InlineData("Web_SaveBanner_UnsavedCountOne")]
    [InlineData("Web_SaveBanner_LegendOff")]
    [InlineData("Web_SaveBanner_ConfirmTitle")]
    [InlineData("Web_SaveBanner_ConfirmText")]
    [InlineData("Web_SaveBanner_ConfirmSave")]
    [InlineData("Web_SaveBanner_LeaveText")]
    [InlineData("Web_SaveBanner_ChangedMark")]
    public void Keys_ExistInBothCultures(string key)
    {
        var en = Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("en"));
        var de = Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("de"));
        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.False(string.IsNullOrWhiteSpace(de));
        Assert.NotEqual(en, de);
    }
}
