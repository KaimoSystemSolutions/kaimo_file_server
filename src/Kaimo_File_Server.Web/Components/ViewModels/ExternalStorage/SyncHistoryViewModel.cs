using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Change history of one sync: run selection, delta tree (<c>.Tree.cs</c>), inspector
/// (<c>.Inspector.cs</c>) and the deleted-syncs list (<c>.Deleted.cs</c>). Whoever sees a sync
/// in the sync administration sees its history; a deleted sync needs global SyncAdmin.
/// </summary>
public sealed partial class SyncHistoryViewModel(
    ISyncRunRepository runs,
    ISyncDefinitionRepository syncDefinitions,
    IManagementAuthService managementAuth,
    IUserContextFactory userContextFactory,
    AuthenticationStateProvider authenticationState,
    IUserRepository users,
    IConfigRepository config,
    ILogger<SyncHistoryViewModel> logger)
{
    public const int RunListSize = 200;

    private UserContext? _actor;

    public Guid DefinitionId { get; private set; }
    public bool IsLoading { get; private set; }
    public bool IsDenied { get; private set; }
    public string? ErrorMessage { get; private set; }

    /// <summary>Runs of the sync, newest first (the deletion row is kept apart).</summary>
    public IReadOnlyList<SyncRun> Runs { get; private set; } = [];

    /// <summary>The record written when the sync was deleted; <c>null</c> while it exists.</summary>
    public SyncRun? DeletionRecord { get; private set; }

    public string? DeletedByName { get; private set; }
    public SyncRun? SelectedRun { get; private set; }
    public IReadOnlyList<SyncRunItem> Items { get; private set; } = [];

    private int SelectedIndex => SelectedRun is null ? -1 : IndexOf(SelectedRun.Id);
    public bool HasOlder => SelectedIndex >= 0 && SelectedIndex < Runs.Count - 1;
    public bool HasNewer => SelectedIndex > 0;

    public async Task LoadAsync(Guid definitionId)
    {
        DefinitionId = definitionId;
        IsLoading = true;
        IsDenied = false;
        ErrorMessage = null;
        Runs = [];
        DeletionRecord = null;
        DeletedByName = null;
        await SelectAsync(null);
        try
        {
            _actor ??= await GetActorAsync();
            if (_actor is null || !await CanSeeAsync(_actor, definitionId))
            {
                IsDenied = true;
                return;
            }

            var all = await runs.ListRunsAsync(definitionId, RunListSize);
            Runs = all.Where(run => run.Kind == SyncRunKind.Run).ToArray();
            DeletionRecord = all.FirstOrDefault(run => run.Kind == SyncRunKind.DefinitionDeleted);
            if (DeletionRecord?.ActorUserId is { } deleterId)
                DeletedByName = (await users.GetByIdAsync(deleterId))?.Name;
            await SelectAsync(Runs.FirstOrDefault());
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unable to load the history of sync {SyncId}", definitionId);
            ErrorMessage = Text("Web_SyncHistory_LoadFailed");
        }
        finally
        {
            IsLoading = false;
        }
    }

    public Task SelectOlderAsync() => HasOlder ? SelectAsync(Runs[SelectedIndex + 1]) : Task.CompletedTask;
    public Task SelectNewerAsync() => HasNewer ? SelectAsync(Runs[SelectedIndex - 1]) : Task.CompletedTask;

    public Task SelectRunAsync(Guid runId)
    {
        int index = IndexOf(runId);
        return index < 0 ? Task.CompletedTask : SelectAsync(Runs[index]);
    }

    private async Task SelectAsync(SyncRun? run)
    {
        SelectedRun = run;
        SelectedRow = null;
        PathHistory = [];
        Items = run is null ? [] : await runs.GetItemsAsync(run.Id);
        RebuildTree();
    }

    private int IndexOf(Guid runId)
    {
        for (int i = 0; i < Runs.Count; i++)
            if (Runs[i].Id == runId)
                return i;
        return -1;
    }

    /// <summary>Same share scope as the sync administration; a deleted sync needs global SyncAdmin.</summary>
    private async Task<bool> CanSeeAsync(UserContext actor, Guid definitionId)
    {
        var definition = await syncDefinitions.GetAsync(definitionId);
        if (definition is null || definition.MigrationSource == SyncDefinition.DeletedByFirstClassEditorSource)
            return await managementAuth.HasGlobalPermissionAsync(actor, ManagementPermission.SyncAdmin);
        var scope = await managementAuth.GetAuthorizedShareIdsAnyAsync(actor, ManagementPermission.SyncAdmin);
        return scope.IsUnrestricted || scope.ScopeIds.Contains(definition.LocalShareId);
    }

    private async Task<UserContext?> GetActorAsync()
    {
        var state = await authenticationState.GetAuthenticationStateAsync();
        string? username = state.User.Identity?.Name;
        return string.IsNullOrWhiteSpace(username)
            ? null
            : await userContextFactory.CreateByUsernameAsync(username);
    }

    private static string Text(string key) => Resources.ResourceManager.GetString(key) ?? key;
}
