namespace Kaimo_File_Server.Web.Components.Shared;

/// <summary>
/// Cascaded by a page whose sections save through a <see cref="SaveBanner"/> (e.g. Settings):
/// the banner on screen registers here, so the page can ask about unsaved changes before a
/// tab switch or navigation and save or discard them from its leave dialog.
/// </summary>
public sealed class UnsavedChangesGuard
{
    internal SaveBanner? Active { get; set; }

    /// <summary>The banner on screen has unsaved changes.</summary>
    public bool IsDirty => Active?.IsVisible == true;

    /// <summary>The changes can be saved (no validation error blocks them).</summary>
    public bool CanSave => Active?.CanSave == true;

    /// <summary>What saving would do that the user should confirm (e.g. a service switched off).</summary>
    public IReadOnlyList<string> Warnings => Active?.CurrentWarnings() ?? [];

    /// <summary>Saves through the banner's owner; afterwards <see cref="IsDirty"/> tells whether it worked.</summary>
    public Task SaveAsync() => Active?.SaveNowAsync() ?? Task.CompletedTask;

    /// <summary>Restores the stored state through the banner's owner.</summary>
    public Task DiscardAsync() => Active?.DiscardNowAsync() ?? Task.CompletedTask;
}
