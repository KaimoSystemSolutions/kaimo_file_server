using Kaimo_File_Server.Web.Services.Ui;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Unsaved-changes tracking for the two forms of this view model that save through the save
/// banner: the domain list ("Domains" tab) and the SMB networks ("Access restrictions" tab).
/// The access rules have their own editor with its own Save and are not tracked here.
/// </summary>
public sealed partial class AccessSettingsViewModel
{
    private FormBaseline<(List<string> Addresses, int DefaultIndex)>? _domainsBaseline;
    private FormBaseline<string>? _smbNetworksBaseline;

    public FormBaseline<(List<string> Addresses, int DefaultIndex)> DomainsBaseline => _domainsBaseline ??= new(
        () => (Addresses, DefaultIndex),
        v => (Addresses, DefaultIndex) = v);

    public FormBaseline<string> SmbNetworksBaseline => _smbNetworksBaseline ??= new(
        () => SmbNetworks.ReplaceLineEndings("\n"),
        v => SmbNetworks = v);

    /// <summary>The domain list differs from the stored one.</summary>
    public bool HasUnsavedDomains => DomainsBaseline.IsDirty;

    /// <summary>Mark of one address row: not in the stored list, i.e. new or edited.</summary>
    public ChangeMark DomainMark(string address)
        => DomainsBaseline.Saved.Addresses?.Contains(address) == false ? ChangeMark.Changed : ChangeMark.None;

    /// <summary>Mark of the default choice: another address is the default, wherever it stands in the list.</summary>
    public ChangeMark DefaultDomainMark
        => DomainsBaseline.Mark(d => d.Addresses.ElementAtOrDefault(d.DefaultIndex));

    public void DiscardDomains() => DomainsBaseline.Discard();

    /// <summary>The SMB network list differs from the stored one.</summary>
    public bool HasUnsavedSmbNetworks => SmbNetworksBaseline.IsDirty;

    public void DiscardSmbNetworks() => SmbNetworksBaseline.Discard();
}
