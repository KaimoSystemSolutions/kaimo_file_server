using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.DynamicHelpers;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>
/// Settings tabs that save through the save banner: each tab knows whether it differs from the
/// stored state, Discard restores it, and a successful save makes it clean again.
/// </summary>
public partial class SettingsViewModelSmbTests
{
    private static async Task<Harness> LoadedSettingsHarness()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        await h.Vm.LoadSearchStateAsync();
        return h;
    }

    [Fact]
    public async Task Forms_AfterLoad_AreClean()
    {
        var h = await LoadedSettingsHarness();

        foreach (var form in Enum.GetValues<SettingsForm>())
            Assert.False(h.Vm.IsFormDirty(form), form.ToString());
    }

    [Fact]
    public async Task Forms_Edit_MakesOnlyItsTabDirty_AndEditingBackClears()
    {
        var h = await LoadedSettingsHarness();
        var before = h.Vm.SelectedTimeZone;

        h.Vm.SelectedTimeZone = "America/New_York";

        Assert.True(h.Vm.IsFormDirty(SettingsForm.Region));
        Assert.False(h.Vm.IsFormDirty(SettingsForm.Security));

        h.Vm.SelectedTimeZone = before;
        Assert.False(h.Vm.IsFormDirty(SettingsForm.Region));
    }

    [Fact]
    public async Task Forms_Discard_RestoresTheStoredValues()
    {
        var h = await LoadedSettingsHarness();
        var minLength = h.Vm.PwPolicy.MinLength;
        h.Vm.PwPolicy.MinLength = minLength + 5;
        h.Vm.SessionRevalidationSeconds += 30;

        h.Vm.DiscardForm(SettingsForm.Security);

        Assert.False(h.Vm.IsFormDirty(SettingsForm.Security));
        Assert.Equal(minLength, h.Vm.PwPolicy.MinLength);
    }

    [Fact]
    public async Task Forms_SaveSecurity_WritesOnlyTheChangedPart_AndIsCleanAfterwards()
    {
        var h = await LoadedSettingsHarness();
        h.Vm.SessionRevalidationSeconds += 30;

        var saved = await h.Vm.SaveFormAsync(SettingsForm.Security);

        Assert.True(saved);
        h.Config.Verify(c => c.SetAsync(SessionSecuritySettings.RevalidationSecondsKey, It.IsAny<int>()), Times.Once);
        h.Config.Verify(c => c.SetAsync(PasswordPolicy.ConfigKey, It.IsAny<PasswordPolicy>()), Times.Never);
        Assert.False(h.Vm.IsFormDirty(SettingsForm.Security));
    }

    [Fact]
    public async Task Forms_SaveFails_StaysDirty()
    {
        var h = await LoadedSettingsHarness();
        h.Config.Setup(c => c.SetAsync(PasswordPolicy.ConfigKey, It.IsAny<PasswordPolicy>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        h.Vm.PwPolicy.RequireDigit = !h.Vm.PwPolicy.RequireDigit;

        var saved = await h.Vm.SaveFormAsync(SettingsForm.Security);

        Assert.False(saved);
        Assert.True(h.Vm.IsFormDirty(SettingsForm.Security));
    }

    [Fact]
    public async Task Forms_ContextMenuCell_ToggledTwice_IsClean()
    {
        var h = await LoadedSettingsHarness();
        var (id, scope) = h.Vm.OrderedCommands
            .SelectMany(c => SettingsViewModel.ContextScopes.Select(s => (c.Id, s)))
            .First(x => h.Vm.IsValidCell(x.Id, x.s));

        h.Vm.ToggleCell(id, scope);
        Assert.True(h.Vm.IsFormDirty(SettingsForm.ContextMenu));

        h.Vm.ToggleCell(id, scope);
        Assert.False(h.Vm.IsFormDirty(SettingsForm.ContextMenu));
    }

    [Fact]
    public async Task Forms_ContextMenu_DiscardRestoresTheMatrix()
    {
        var h = await LoadedSettingsHarness();
        var id = h.Vm.OrderedCommands[0].Id;
        var on = SettingsViewModel.ContextScopes.Where(s => h.Vm.IsCellOn(id, s)).ToList();
        h.Vm.ToggleRow(id);

        h.Vm.DiscardForm(SettingsForm.ContextMenu);

        Assert.False(h.Vm.IsFormDirty(SettingsForm.ContextMenu));
        Assert.Equal(on, SettingsViewModel.ContextScopes.Where(s => h.Vm.IsCellOn(id, s)).ToList());
    }

    [Fact]
    public async Task Forms_SearchStatusRefresh_KeepsAnUnsavedEngineChoice()
    {
        var h = await LoadedSettingsHarness();
        var other = h.Vm.SearchEngineSelected == SearchEngine.Local ? SearchEngine.Elasticsearch : SearchEngine.Local;
        h.Vm.ToggleSearchEngine(other, true);

        await h.Vm.LoadSearchStateAsync();

        Assert.Equal(other, h.Vm.SearchEngineSelected);
        Assert.True(h.Vm.IsFormDirty(SettingsForm.Search));
    }
}
