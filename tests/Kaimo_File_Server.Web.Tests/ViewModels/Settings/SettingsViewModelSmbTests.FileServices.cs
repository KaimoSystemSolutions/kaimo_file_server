using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.DataServices;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Controllers.WebDav;
using Kaimo_File_Server.Web.Services.Security;
using Kaimo_File_Server.Web.Services.Ui;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>
/// The "File services" tab edits the global switches, the WebDAV options and the SMB protocol
/// options as one form: changes are tracked against the stored state, one Save writes all of
/// them, Discard restores the stored state, and the outcome is reported as a toast.
/// </summary>
public partial class SettingsViewModelSmbTests
{
    private static async Task<Harness> LoadedFileServicesHarness()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        foreach (var t in h.Toasts.Toasts.ToList()) h.Toasts.Remove(t.Id);
        return h;
    }

    [Fact]
    public async Task FileServices_AfterLoad_HaveNoUnsavedChanges()
    {
        var h = await LoadedFileServicesHarness();

        Assert.False(h.Vm.HasUnsavedFileServiceChanges);
        Assert.Empty(h.Vm.ChangedFileServiceFields);
        Assert.Empty(h.Vm.ChangedFileServiceCards);
    }

    [Fact]
    public async Task FileServices_EditedField_IsReportedWithItsCard()
    {
        var h = await LoadedFileServicesHarness();

        h.Vm.SmbProtocol.RequireEncryption = !h.Vm.SmbProtocol.RequireEncryption;
        h.Vm.WebDavRequireHttps = !h.Vm.WebDavRequireHttps;

        Assert.True(h.Vm.HasUnsavedFileServiceChanges);
        Assert.Equal([FileServiceField.WebDavRequireHttps, FileServiceField.SmbEncryption],
            h.Vm.ChangedFileServiceFields.OrderBy(f => f));
        Assert.True(h.Vm.IsFileServiceFieldChanged(FileServiceField.SmbEncryption));
        Assert.False(h.Vm.IsFileServiceFieldChanged(FileServiceField.SmbSigning));
        Assert.Equal([FileServiceCard.Smb, FileServiceCard.WebDav], h.Vm.ChangedFileServiceCards.OrderBy(c => c));
    }

    [Fact]
    public async Task FileServices_GlobalSwitches_BelongToTheirCards()
    {
        var h = await LoadedFileServicesHarness();

        h.Vm.SetServiceEnabled(UserServiceAccess.App, false);
        h.Vm.SetServiceEnabled(UserServiceAccess.Smb, false);

        Assert.Equal([FileServiceCard.WebAndApp, FileServiceCard.Smb], h.Vm.ChangedFileServiceCards.OrderBy(c => c));
    }

    [Fact]
    public async Task FileServices_EditedBackToStoredValue_IsNotAChange()
    {
        var h = await LoadedFileServicesHarness();
        var original = h.Vm.SmbProtocol.MinVersion;

        h.Vm.SmbProtocol.MinVersion = SmbProtocolVersion.Smb300;
        h.Vm.SmbProtocol.MinVersion = original;

        Assert.False(h.Vm.HasUnsavedFileServiceChanges);
    }

    [Fact]
    public async Task FileServices_Discard_RestoresTheStoredState()
    {
        var h = await LoadedFileServicesHarness();
        h.Vm.SetServiceEnabled(UserServiceAccess.WebDav, false);
        h.Vm.SmbProtocol.EnableAuditLog = !h.Vm.SmbProtocol.EnableAuditLog;
        var auditBefore = !h.Vm.SmbProtocol.EnableAuditLog;

        h.Vm.DiscardFileServiceChanges();

        Assert.False(h.Vm.HasUnsavedFileServiceChanges);
        Assert.True(h.Vm.WebDavEnabled);
        Assert.Equal(auditBefore, h.Vm.SmbProtocol.EnableAuditLog);
        h.Config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task FileServices_SavedOnState_IgnoresTheDraft()
    {
        var h = await LoadedFileServicesHarness();

        h.Vm.SetServiceEnabled(UserServiceAccess.Smb, false);

        Assert.True(h.Vm.IsServiceSavedOn(UserServiceAccess.Smb));
        Assert.False(h.Vm.IsServiceEnabled(UserServiceAccess.Smb));
    }

    // Switching a stored-on service off is collected as a warning for the save confirmation
    // instead of asking at the switch (nothing happens before Save).
    [Fact]
    public async Task FileServices_SwitchedOff_ListsOnlyServicesStoredOn()
    {
        var h = await LoadedFileServicesHarness();

        h.Vm.SetServiceEnabled(UserServiceAccess.Smb, false);
        h.Vm.SetServiceEnabled(UserServiceAccess.App, false);

        Assert.Equal([UserServiceAccess.App, UserServiceAccess.Smb], h.Vm.FileServicesBeingSwitchedOff);
        Assert.True(h.Vm.IsServiceBeingSwitchedOff(UserServiceAccess.Smb));
        Assert.False(h.Vm.IsServiceBeingSwitchedOff(UserServiceAccess.Web));
    }

    [Fact]
    public async Task FileServices_SwitchedOffAndOnAgain_IsNoWarning()
    {
        var h = await LoadedFileServicesHarness();

        h.Vm.SetServiceEnabled(UserServiceAccess.Smb, false);
        h.Vm.SetServiceEnabled(UserServiceAccess.Smb, true);

        Assert.Empty(h.Vm.FileServicesBeingSwitchedOff);
    }

    [Fact]
    public async Task FileServices_SwitchingOnAStoredOffService_IsNoWarning()
    {
        var h = await LoadedFileServicesHarness();
        h.Vm.SetServiceEnabled(UserServiceAccess.WebDav, false);
        await h.Vm.SaveFileServicesAsync();

        h.Vm.SetServiceEnabled(UserServiceAccess.WebDav, true);

        Assert.Empty(h.Vm.FileServicesBeingSwitchedOff);
        Assert.True(h.Vm.HasUnsavedFileServiceChanges);
    }

    [Fact]
    public async Task SaveFileServicesAsync_WritesSwitchesAndProtocol_InOneSave()
    {
        var h = await LoadedFileServicesHarness();
        h.Vm.SetServiceEnabled(UserServiceAccess.WebDav, false);
        h.Vm.SmbProtocol.RequireEncryption = true;

        var result = await h.Vm.SaveFileServicesAsync();

        Assert.True(result.Saved);
        Assert.False(result.SmbSwitchChanged);
        h.Config.Verify(c => c.SetAsync(WebDavOptions.EnabledKey, false));
        h.Config.Verify(c => c.SetAsync(DataServiceKeys.EnabledKey("smb"), true));
        h.Config.Verify(c => c.SetAsync(ServiceAccessGate.GlobalKey(UserServiceAccess.App), true));
        Assert.NotNull(h.SavedProtocol);
        Assert.True(h.SavedProtocol!.RequireEncryption);
        Assert.False(h.Vm.HasUnsavedFileServiceChanges);
    }

    [Fact]
    public async Task SaveFileServicesAsync_Success_ShowsOneToastNamingTheChangedCards()
    {
        var h = await LoadedFileServicesHarness();
        h.Vm.SmbProtocol.RequireSigning = !h.Vm.SmbProtocol.RequireSigning;

        await h.Vm.SaveFileServicesAsync();

        var toast = Assert.Single(h.Toasts.Toasts);
        Assert.Equal(ToastType.Success, toast.Type);
        Assert.Equal(string.Format(Resources.Web_Settings_FileServicesSaved, Resources.Web_FileServices_Service_Smb), toast.Text);
    }

    [Fact]
    public async Task SaveFileServicesAsync_SmbSwitchChanged_IsReported()
    {
        var h = await LoadedFileServicesHarness();
        h.Vm.SetServiceEnabled(UserServiceAccess.Smb, false);

        var result = await h.Vm.SaveFileServicesAsync();

        Assert.True(result.Saved);
        Assert.True(result.SmbSwitchChanged);
        Assert.False(h.Vm.IsServiceSavedOn(UserServiceAccess.Smb));
    }

    [Fact]
    public async Task SaveFileServicesAsync_InvertedRange_IsRejectedWithoutWriting()
    {
        var h = await LoadedFileServicesHarness();
        h.Vm.SmbProtocol.MinVersion = SmbProtocolVersion.Smb311;
        h.Vm.SmbProtocol.MaxVersion = SmbProtocolVersion.Smb202;

        Assert.True(h.Vm.IsSmbVersionRangeInvalid);
        var result = await h.Vm.SaveFileServicesAsync();

        Assert.False(result.Saved);
        Assert.Null(h.SavedProtocol);
        h.Config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        // The field shows the problem; the user's input is kept as typed.
        Assert.Equal(SmbProtocolVersion.Smb202, h.Vm.SmbProtocol.MaxVersion);
        Assert.True(h.Vm.HasUnsavedFileServiceChanges);
    }

    [Fact]
    public async Task SaveFileServicesAsync_WithoutChanges_DoesNothing()
    {
        var h = await LoadedFileServicesHarness();

        var result = await h.Vm.SaveFileServicesAsync();

        Assert.False(result.Saved);
        Assert.Empty(h.Toasts.Toasts);
        Assert.Null(h.SavedProtocol);
    }

    [Fact]
    public async Task SaveFileServicesAsync_StoreFails_ShowsErrorToast_AndKeepsTheChanges()
    {
        var h = await LoadedFileServicesHarness();
        h.Config.Setup(c => c.SetAsync(SmbProtocolSettings.ConfigKey, It.IsAny<SmbProtocolSettings>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        h.Vm.SmbProtocol.RequireEncryption = !h.Vm.SmbProtocol.RequireEncryption;

        var result = await h.Vm.SaveFileServicesAsync();

        Assert.False(result.Saved);
        var toast = Assert.Single(h.Toasts.Toasts);
        Assert.Equal(ToastType.Error, toast.Type);
        Assert.Equal(Resources.Web_Settings_FileServicesSaveFailed, toast.Text);
        Assert.True(h.Vm.HasUnsavedFileServiceChanges);
    }

    [Fact]
    public async Task SaveFileServicesAsync_WithoutPermission_FailsAndDoesNotWrite()
    {
        var h = new Harness(canManageDataServices: false);
        await h.Vm.LoadAsync();

        var result = await h.Vm.SaveFileServicesAsync();

        Assert.False(result.Saved);
        h.Config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Theory]
    [InlineData("Web_Settings_FileServicesSaved")]
    [InlineData("Web_Settings_FileServicesSaveFailed")]
    [InlineData("Web_FileServices_Card_WebAndApp")]
    [InlineData("Web_FileServices_Discard")]
    [InlineData("Web_FileServices_RangeInvalid")]
    [InlineData("Web_FileServices_DisableText")]
    [InlineData("Web_FileServices_DisableTextNoCount")]
    [InlineData("Web_FileServices_LeaveTitle")]
    [InlineData("Web_FileServices_LeaveStay")]
    [InlineData("Web_FileServices_LeaveSave")]
    [InlineData("Web_Settings_Tab_ServiceAccess")]
    public void FileServiceKeys_ExistInBothCultures(string key)
    {
        Assert.False(string.IsNullOrWhiteSpace(Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("en"))));
        Assert.False(string.IsNullOrWhiteSpace(Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("de"))));
        Assert.NotEqual(
            Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("en")),
            Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("de")));
    }
}
