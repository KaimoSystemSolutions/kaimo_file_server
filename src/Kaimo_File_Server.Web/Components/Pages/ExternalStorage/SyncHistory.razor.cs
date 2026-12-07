using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Web.Components.Shared;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components;

namespace Kaimo_File_Server.Web.Components.Pages.ExternalStorage;

/// <summary>
/// Change history of one sync (also of a deleted one): run selector, the Changes / Moves /
/// Problems tabs and the inspector beside them.
/// </summary>
public partial class SyncHistory
{
    [Parameter] public Guid Id { get; set; }

    private HistoryTab _tab = HistoryTab.Changes;

    protected override async Task OnParametersSetAsync()
    {
        _tab = HistoryTab.Changes;
        await VM.LoadAsync(Id);
    }

    private string BackHref => VM.DeletionRecord is null
        ? $"/external-storage?sync={Id}"
        : "/external-storage/syncs/deleted";

    /// <summary>"Fotos – Synchronisation vom 07.12.2026 21:32"; connection and mode are fact tiles.</summary>
    private string Heading => VM.SelectedRun is { } run
        ? string.Format(R("Web_SyncHistory_Heading"), run.DisplayName, DateFmt.FormatDateTime(run.StartedAtUtc))
        : VM.DeletionRecord?.DisplayName ?? R("Web_SyncHistory_Title");

    /// <summary>Hover text of the connection tile: connection and remote folder.</summary>
    private static string JoinPath(string connection, string remotePath)
        => string.IsNullOrEmpty(remotePath) ? connection : $"{connection}: {remotePath}";

    private string Duration(SyncRun run)
    {
        // An abandoned run is closed as interrupted without a finish time: no duration to show.
        if (run.FinishedAtUtc is not { } finished)
            return run.Status == SyncRunStatus.Running ? R("Web_SyncHistory_Running") : "";
        var span = finished - run.StartedAtUtc;
        return span.TotalHours >= 1 ? $@"{(int)span.TotalHours}:{span:mm\:ss}" : span.ToString(@"m\:ss");
    }

    /// <summary>"Failed: 3" under the status, so a partial failure is visible without the Problems tab.</summary>
    private static string? FailedHint(SyncRun run) => run.FailureCount > 0
        ? string.Format(R("Web_SyncHistory_CountTitle"), run.FailureCount.ToString("N0"), R("Web_SyncHistory_Kind_Failed"))
        : null;

    /// <summary>Distribution bar of the change types; the colours match the --change-* tokens.</summary>
    private static IReadOnlyList<FactTileSegment> Segments(SyncChangeCounts counts) =>
    [
        new(counts.Created, R("Web_SyncHistory_Kind_Created"), TileColor.Success),
        new(counts.Changed, R("Web_SyncHistory_Kind_Changed"), TileColor.Info),
        new(counts.Moved, R("Web_SyncHistory_Kind_Moved"), TileColor.Group),
        new(counts.Deleted, R("Web_SyncHistory_Kind_Deleted"), TileColor.Danger)
    ];

    private string DeletionText(SyncRun deletion)
        => VM.DeletedByName is { } name
            ? string.Format(R("Web_SyncHistory_DeletedBy"), DateFmt.FormatDateTime(deletion.StartedAtUtc), name)
            : string.Format(R("Web_SyncHistory_DeletedAt"), DateFmt.FormatDateTime(deletion.StartedAtUtc));

    /// <summary>The recorded rows, or the exact run counters when the rows were capped.</summary>
    private SyncChangeCounts HeaderCounts(SyncRun run) => run.ItemsTruncated
        ? new SyncChangeCounts(run.CreatedToLocal + run.CreatedToRemote, run.ChangedToLocal + run.ChangedToRemote,
            run.MovedGuessed, run.DeletedLocal + run.DeletedRemote)
        : VM.Totals;

    internal static StatusTone Tone(SyncRunStatus status) => status switch
    {
        SyncRunStatus.Succeeded => StatusTone.Positive,
        SyncRunStatus.Failed => StatusTone.Negative,
        SyncRunStatus.PartiallyFailed or SyncRunStatus.Interrupted => StatusTone.Warning,
        _ => StatusTone.Neutral
    };

    private static string R(string key) => Resources.ResourceManager.GetString(key) ?? key;

    private enum HistoryTab { Changes, Moves, Problems }
}
