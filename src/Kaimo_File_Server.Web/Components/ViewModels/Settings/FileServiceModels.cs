using Kaimo_File_Server.Core.Services.DataServices;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>One editable value on the "File services" tab, used to mark unsaved changes.</summary>
public enum FileServiceField
{
    App,
    Web,
    Smb,
    WebDav,
    WebDavRequireHttps,
    SmbMinVersion,
    SmbMaxVersion,
    SmbSigning,
    SmbEncryption,
    SmbWsDiscovery,
    SmbAuditLog,
}

/// <summary>The cards of the "File services" tab, in display order.</summary>
public enum FileServiceCard
{
    WebAndApp,
    Smb,
    WebDav,
}

/// <summary>A service's global switch was flipped on the "File services" tab.</summary>
public sealed record ServiceToggle(Kaimo_File_Server.Core.Domain.Identity.UserServiceAccess Service, bool On);

/// <summary>Outcome of saving the "File services" tab.</summary>
/// <param name="Saved">Whether anything was written.</param>
/// <param name="SmbSwitchChanged">The SMB on/off switch changed, so the Host will start or stop the service.</param>
public sealed record FileServiceSaveResult(bool Saved, bool SmbSwitchChanged);

/// <summary>Value snapshot of everything the "File services" tab edits; compared to find unsaved changes.</summary>
internal sealed record FileServiceState(
    bool App,
    bool Web,
    bool Smb,
    bool WebDav,
    bool WebDavRequireHttps,
    SmbProtocolVersion SmbMinVersion,
    SmbProtocolVersion SmbMaxVersion,
    bool SmbSigning,
    bool SmbEncryption,
    bool SmbWsDiscovery,
    bool SmbAuditLog)
{
    public object Get(FileServiceField field) => field switch
    {
        FileServiceField.App => App,
        FileServiceField.Web => Web,
        FileServiceField.Smb => Smb,
        FileServiceField.WebDav => WebDav,
        FileServiceField.WebDavRequireHttps => WebDavRequireHttps,
        FileServiceField.SmbMinVersion => SmbMinVersion,
        FileServiceField.SmbMaxVersion => SmbMaxVersion,
        FileServiceField.SmbSigning => SmbSigning,
        FileServiceField.SmbEncryption => SmbEncryption,
        FileServiceField.SmbWsDiscovery => SmbWsDiscovery,
        FileServiceField.SmbAuditLog => SmbAuditLog,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };

    public static FileServiceCard CardOf(FileServiceField field) => field switch
    {
        FileServiceField.App or FileServiceField.Web => FileServiceCard.WebAndApp,
        FileServiceField.WebDav or FileServiceField.WebDavRequireHttps => FileServiceCard.WebDav,
        _ => FileServiceCard.Smb,
    };
}
