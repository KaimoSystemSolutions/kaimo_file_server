using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Run selection: the bars of the strip and stepping through the runs. A sync may run every
/// minute, so runs that changed nothing are left out (by the query) unless the user asks for them.
/// </summary>
public sealed partial class SyncHistoryViewModel
{
    public const int RunListSize = 200;
    public const int StripSize = 14;

    /// <summary>Listed runs of the sync, newest first (the deletion row is kept apart).</summary>
    public IReadOnlyList<SyncRun> Runs { get; private set; } = [];

    public bool OnlyRunsWithChanges { get; private set; } = true;

    /// <summary>False when no run changed anything: the filter would leave nothing.</summary>
    public bool CanFilterRuns { get; private set; }

    /// <summary>The page of <see cref="Runs"/> that holds the selected run, oldest first.</summary>
    public SyncRun[] StripRuns
        => [.. Runs.Skip(Math.Max(SelectedIndex, 0) / StripSize * StripSize).Take(StripSize).Reverse()];

    public SyncRun? SelectedRun { get; private set; }
    public IReadOnlyList<SyncRunItem> Items { get; private set; } = [];

    /// <summary>Current name of the share of the selected run (or of the deleted sync); <c>null</c> when the share is gone.</summary>
    public string? ShareName { get; private set; }

    private Guid? _shareId;

    private int SelectedIndex => SelectedRun is null ? -1 : IndexOf(SelectedRun.Id);
    public bool HasOlder => SelectedIndex >= 0 && SelectedIndex < Runs.Count - 1;
    public bool HasNewer => SelectedIndex > 0;

    public Task SelectOlderAsync() => HasOlder ? SelectAsync(Runs[SelectedIndex + 1]) : Task.CompletedTask;
    public Task SelectNewerAsync() => HasNewer ? SelectAsync(Runs[SelectedIndex - 1]) : Task.CompletedTask;

    public Task SelectRunAsync(Guid runId)
    {
        int index = IndexOf(runId);
        return index < 0 ? Task.CompletedTask : SelectAsync(Runs[index]);
    }

    /// <summary>Lists the runs again; the selected run stays selected while it is still listed.</summary>
    public async Task SetOnlyRunsWithChangesAsync(bool onlyWithChanges)
    {
        OnlyRunsWithChanges = onlyWithChanges;
        await ListRunsAsync();
        if (SelectedIndex < 0)
            await SelectAsync(Runs.FirstOrDefault());
    }

    /// <returns>The listed rows, including the deletion row of a deleted sync.</returns>
    private async Task<IReadOnlyList<SyncRun>> ListRunsAsync()
    {
        var all = await runs.ListRunsAsync(DefinitionId, RunListSize, OnlyRunsWithChanges);
        Runs = all.Where(run => run.Kind == SyncRunKind.Run).ToArray();
        return all;
    }

    private async Task SelectAsync(SyncRun? run)
    {
        SelectedRun = run;
        SelectedRow = null;
        PathHistory = [];
        // Another run may be selected while a query runs: its result then belongs to nobody.
        var shareId = (run ?? DeletionRecord)?.LocalShareId;
        if (shareId != _shareId)
        {
            var name = shareId is { } id ? (await shares.GetByIdAsync(id))?.Name : null;
            if (SelectedRun != run)
                return;
            (ShareName, _shareId) = (name, shareId);
        }
        IReadOnlyList<SyncRunItem> items = run is null ? [] : await runs.GetItemsAsync(run.Id);
        if (SelectedRun != run)
            return;
        Items = items;
        ResetTree();
    }

    private int IndexOf(Guid runId)
    {
        for (int i = 0; i < Runs.Count; i++)
            if (Runs[i].Id == runId)
                return i;
        return -1;
    }
}
