using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Web.Services.Ui;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// "File services" tab as one form: unsaved changes are found by comparing the working copy
/// with the state last loaded or saved, one Save writes everything, Discard restores it.
/// </summary>
public partial class SettingsViewModel
{
    private FileServiceState? _savedFileServices;

    private FileServiceState CurrentFileServiceState() => new(
        AppEnabled, WebEnabled, SmbEnabled, WebDavEnabled, WebDavRequireHttps,
        SmbProtocol.MinVersion, SmbProtocol.MaxVersion, SmbProtocol.RequireSigning,
        SmbProtocol.RequireEncryption, SmbProtocol.EnableWsDiscovery, SmbProtocol.EnableAuditLog);

    private void MarkFileServicesSaved() => _savedFileServices = CurrentFileServiceState();

    /// <summary>Fields whose working copy differs from the stored value, in display order.</summary>
    public IReadOnlyList<FileServiceField> ChangedFileServiceFields
    {
        get
        {
            if (_savedFileServices is not { } saved) return [];
            var current = CurrentFileServiceState();
            return Enum.GetValues<FileServiceField>().Where(f => !Equals(current.Get(f), saved.Get(f))).ToList();
        }
    }

    public bool HasUnsavedFileServiceChanges => ChangedFileServiceFields.Count > 0;

    /// <summary>How the field is marked: red for an option switched off, yellow for any other change.</summary>
    public ChangeMark FileServiceMark(FileServiceField field)
        => _savedFileServices is { } saved ? ChangeMarks.Of(saved.Get(field), CurrentFileServiceState().Get(field)) : ChangeMark.None;

    public bool IsFileServiceFieldChanged(FileServiceField field) => FileServiceMark(field) != ChangeMark.None;

    /// <summary>Any service or option is being switched off (red mark, explained in the banner).</summary>
    public bool HasFileServiceSwitchedOff
        => Enum.GetValues<FileServiceField>().Any(f => FileServiceMark(f) == ChangeMark.Off);

    /// <summary>Cards holding at least one unsaved change, in display order.</summary>
    public IReadOnlyList<FileServiceCard> ChangedFileServiceCards =>
        ChangedFileServiceFields.Select(FileServiceState.CardOf).Distinct().Order().ToList();

    /// <summary>The SMB minimum dialect is newer than the maximum; the form cannot be saved like that.</summary>
    public bool IsSmbVersionRangeInvalid => SmbProtocol.MinVersion > SmbProtocol.MaxVersion;

    /// <summary>Whether the service is switched on in the stored state (not the working copy).</summary>
    public bool IsServiceSavedOn(UserServiceAccess service)
    {
        if (_savedFileServices is not { } saved) return IsServiceEnabled(service);
        return service switch
        {
            UserServiceAccess.App => saved.App,
            UserServiceAccess.Web => saved.Web,
            UserServiceAccess.Smb => saved.Smb,
            UserServiceAccess.WebDav => saved.WebDav,
            _ => throw new ArgumentOutOfRangeException(nameof(service), service, "Exactly one service expected."),
        };
    }

    /// <summary>Services that are on in the stored state but off in the working copy, in display order.</summary>
    public IReadOnlyList<UserServiceAccess> FileServicesBeingSwitchedOff =>
        FileServiceAccessViewModel.Services.Where(IsServiceBeingSwitchedOff).ToList();

    /// <summary>Saving would switch this service off for everyone.</summary>
    public bool IsServiceBeingSwitchedOff(UserServiceAccess service)
        => IsServiceSavedOn(service) && !IsServiceEnabled(service);

    /// <summary>Localized card name, as used in the save toast and the save bar.</summary>
    public static string FileServiceCardName(FileServiceCard card) => card switch
    {
        FileServiceCard.WebAndApp => Resources.Web_FileServices_Card_WebAndApp,
        FileServiceCard.Smb => Resources.Web_FileServices_Service_Smb,
        _ => Resources.Web_FileServices_Service_WebDav,
    };

    /// <summary>Throws away the working copy and restores the stored state.</summary>
    public void DiscardFileServiceChanges()
    {
        if (_savedFileServices is not { } saved) return;
        AppEnabled = saved.App;
        WebEnabled = saved.Web;
        SmbEnabled = saved.Smb;
        WebDavEnabled = saved.WebDav;
        WebDavRequireHttps = saved.WebDavRequireHttps;
        SmbProtocol.MinVersion = saved.SmbMinVersion;
        SmbProtocol.MaxVersion = saved.SmbMaxVersion;
        SmbProtocol.RequireSigning = saved.SmbSigning;
        SmbProtocol.RequireEncryption = saved.SmbEncryption;
        SmbProtocol.EnableWsDiscovery = saved.SmbWsDiscovery;
        SmbProtocol.EnableAuditLog = saved.SmbAuditLog;
    }

    /// <summary>
    /// Saves the whole tab: global switches, WebDAV options and SMB protocol options. The outcome
    /// is a toast (DESIGN_SPEC §10.3); an inverted SMB dialect range is shown at the field and
    /// blocks saving. On failure the working copy stays as it is, so nothing typed is lost.
    /// </summary>
    public async Task<FileServiceSaveResult> SaveFileServicesAsync()
    {
        ErrorMessage = null;
        SuccessMessage = null;
        var nothing = new FileServiceSaveResult(false, false);

        if (!CanManageDataServices)
        {
            ErrorMessage = Resources.Web_Settings_NoPermissionDataServices;
            return nothing;
        }
        var cards = ChangedFileServiceCards;
        if (cards.Count == 0 || IsSmbVersionRangeInvalid) return nothing;

        bool smbSwitchChanged = _savedFileServices is { } saved && saved.Smb != SmbEnabled;
        try
        {
            await WriteServiceSwitchesAsync();
            await WriteSmbProtocolAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the file service settings");
            ErrorMessage = Resources.Web_Settings_FileServicesSaveFailed;
            return nothing;
        }

        MarkFileServicesSaved();
        SuccessMessage = string.Format(Resources.Web_Settings_FileServicesSaved,
            string.Join(", ", cards.Select(FileServiceCardName)));
        return new FileServiceSaveResult(true, smbSwitchChanged);
    }
}
