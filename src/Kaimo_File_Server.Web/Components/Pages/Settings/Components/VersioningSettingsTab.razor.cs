using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.Versioning;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Kaimo_File_Server.Infrastructure.Services.Versioning;

namespace Kaimo_File_Server.Web.Components.Pages.Settings.Components;

public partial class VersioningSettingsTab
{
    private const long Mb = 1024 * 1024;

    [Inject] private IVersioningPolicyStore Store { get; set; } = default!;
    [Inject] private ILogger<VersioningSettingsTab> Logger { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;

    /// <summary>Whether the viewer may change global settings; the page only renders this tab for them.</summary>
    [Parameter] public bool CanManage { get; set; }

    private VersioningPolicy _policy = VersioningPolicy.Default();
    private long _maxFileSizeMb;
    private string _patternsText = "";
    private bool _busy;
    private string? _error;

    private bool Locked => _busy || !CanManage;

    // Unsaved changes for the save banner: the whole form against what was last loaded or saved.
    private FormBaseline<(VersioningPolicy Policy, long MaxFileSizeMb, string Patterns)>? _baseline;

    private FormBaseline<(VersioningPolicy Policy, long MaxFileSizeMb, string Patterns)> Baseline => _baseline ??= new(
        () => (_policy, _maxFileSizeMb, _patternsText),
        v => (_policy, _maxFileSizeMb, _patternsText) = v);

    private static string T(string key, string fallback)
        => Resources.ResourceManager.GetString(key) ?? fallback;

    protected override async Task OnInitializedAsync() => Apply(await Store.GetAsync());

    private void Apply(VersioningPolicy policy)
    {
        _policy = policy;
        _maxFileSizeMb = policy.MaxFileSizeBytes / Mb;
        _patternsText = string.Join('\n', policy.ExcludePatterns);
        Baseline.MarkSaved();
    }

    private void RestoreDefaultPatterns()
        => _patternsText = string.Join('\n', VersioningPolicy.DefaultExcludePatterns);

    private async Task SaveAsync()
    {
        // Defence in depth: the page gates the tab, but an event must never save without the right.
        if (!CanManage) return;

        _busy = true;
        _error = null;
        try
        {
            var policy = _policy.Clone();
            policy.MaxFileSizeBytes = Math.Max(0, _maxFileSizeMb) * Mb;
            policy.ExcludePatterns = _patternsText.Split('\n').ToList();
            // Trims blank lines and clamps out-of-range numbers before they leave the page.
            policy.Normalize();
            await Store.SetAsync(policy);
            Apply(await Store.GetAsync());
            // Toast, not a banner: the save button sits far below the tab's top edge.
            Toasts.Show(T("Web_VersioningSettings_Saved", "Versioning settings saved."), ToastType.Success);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Saving the versioning policy failed");
            _error = T("Web_VersioningSettings_SaveFailed", "The versioning settings could not be saved.");
            Toasts.Show(_error, ToastType.Error);
        }
        finally
        {
            _busy = false;
        }
    }
}
