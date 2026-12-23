using Kaimo_File_Server.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Web.Components.ViewModels;

// Filters of the side panel (areas, levels, object, run) and the debug mode of the viewer.
public sealed partial class LogViewerViewModel
{
    // What the run list was read for; toggling any other filter does not read it again.
    private (Guid Object, DateOnly? First, DateOnly? Last)? _runsKey;

    /// <summary>Also shows background lines. Affects the view only: the archive always holds them.</summary>
    public bool DebugMode { get; set; }

    public IReadOnlyList<LogArea> Areas { get; } = Enum.GetValues<LogArea>();

    /// <summary>The picked areas; none picked shows all.</summary>
    public HashSet<LogArea> SelectedAreas { get; } = [];

    /// <summary>All syncs, connections, backup jobs and repositories, once <see cref="LoadObjectsAsync"/> ran.</summary>
    public IReadOnlyList<LogObjectRef> Objects { get; private set; } = [];
    public bool ObjectsUnavailable { get; private set; }
    public LogObjectRef? SelectedObject { get; private set; }

    /// <summary>Runs of <see cref="SelectedObject"/> that reach into the selected date range, newest first.</summary>
    public IReadOnlyList<LogRunRef> Runs { get; private set; } = [];

    /// <summary>Whether <see cref="Runs"/> was read for the current object and date range.</summary>
    public bool RunsLoaded => _runsKey is not null && _runsKey == RunsKey;
    public string? SelectedRun { get; private set; }

    public bool AllLevelsSelected => SelectedLevels.Count == SelectableLevels.Length;

    /// <summary>Filters set in the panel, one per chip.</summary>
    public int ActiveFilterCount
        => SelectedAreas.Count + (AllLevelsSelected ? 0 : 1) + (SelectedObject is null ? 0 : 1) + (SelectedRun is null ? 0 : 1);

    public void SetAreaSelected(LogArea area, bool selected)
    {
        if (selected)
            SelectedAreas.Add(area);
        else
            SelectedAreas.Remove(area);
    }

    public void SelectAllLevels() => SelectedLevels.UnionWith(SelectableLevels);

    /// <summary>Picks an object of <see cref="Objects"/>, or none. Its run is dropped with it.</summary>
    public void SelectObject(Guid? id)
    {
        SelectedObject = id is null ? null : Objects.FirstOrDefault(o => o.Id == id);
        SelectedRun = null;
        Runs = [];
        _runsKey = null;
    }

    public void SelectRun(string? runId)
        => SelectedRun = Runs.Any(run => run.Id == runId) ? runId : null;

    public void ResetPanelFilters()
    {
        SelectedAreas.Clear();
        SelectAllLevels();
        SelectObject(null);
    }

    /// <summary>Loads the choices of the object picker. A failure leaves the log itself usable.</summary>
    public async Task LoadObjectsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAuthorized)
            return;
        try
        {
            Objects = await objectCatalog.ListAsync(cancellationToken);
            ObjectsUnavailable = false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Loading the objects of the log viewer failed");
            ObjectsUnavailable = true;
        }
    }

    /// <summary>A refresh asked for by the user: also picks up runs that started meanwhile.</summary>
    public Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        _runsKey = null;
        return RefreshAsync(cancellationToken);
    }

    // Runs come from the archive rather than the run tables: it also knows connection tests and
    // maintenance runs, and it offers exactly the runs that have log lines.
    // The day before the range is read as well, so a run that crosses midnight has its real start
    // and one that is still going is not missing.
    // ponytail: a run that began more than a day before the range shows its finish time, or is
    // missing while it is still going; read further back if runs ever take that long.
    // ponytail: the reader returns at most 1,000 boundary lines (about 500 runs, newest first);
    // page the query if someone needs older ones, today a shorter date range reaches them.
    private async Task RefreshRunsAsync(CancellationToken cancellationToken)
    {
        if (SelectedObject is not { } target || RunsLoaded)
            return;
        var key = RunsKey;

        var period = new LogArchiveQuery(
            Sources,
            Limit: MaxFetch,
            UtcDate: FilterDateUtc,
            DateZoneId: DateZoneId,
            UtcDateTo: LastDay,
            Context: new Dictionary<string, string> { [target.Type] = LogCorrelation.Format(target.Id) },
            EventIds: LogClassifier.RunBoundaryEvents);
        var (first, last) = period.DayRange;
        var result = await reader.QueryAsync(
            period with { UtcDate = first is { DayNumber: > 0 } day ? day.AddDays(-1) : first, UtcDateTo = last },
            cancellationToken);
        // Another object was picked while the archive was read; its own refresh follows.
        if (SelectedObject != target)
            return;

        Runs = result.Entries
            .Where(entry => entry.Context?.ContainsKey(LogCorrelation.Run) == true)
            .GroupBy(entry => entry.Context![LogCorrelation.Run])
            .Where(run => run.Any(entry => period.IsOnSelectedDay(entry.TimestampUtc)) || run.All(IsRunStart))
            .Select(run => ToRun(run.Key, run.MinBy(entry => entry.TimestampUtc)!, target))
            .OrderByDescending(run => run.StartedUtc)
            .ToList();
        _runsKey = key;
        SelectRun(SelectedRun);
    }

    private (Guid, DateOnly?, DateOnly?)? RunsKey
        => SelectedObject is null ? null : (SelectedObject.Id, FilterDateUtc, LastDay);

    private static bool IsRunStart(LogArchiveEntry entry)
        => entry.EventId == LogEvents.SyncRunStarted.Id || entry.EventId == LogEvents.BackupRunStarted.Id;

    private static LogRunRef ToRun(string id, LogArchiveEntry first, LogObjectRef target)
    {
        var context = first.Context!;
        var name = target.Type is LogCorrelation.Sync or LogCorrelation.BackupJob
            ? null
            : context.GetValueOrDefault(LogCorrelation.NameKey(LogCorrelation.Sync))
              ?? context.GetValueOrDefault(LogCorrelation.NameKey(LogCorrelation.BackupJob));
        return new LogRunRef(id, first.TimestampUtc, context.GetValueOrDefault(LogCorrelation.Operation), name);
    }

    private Dictionary<string, string>? CreateContext()
    {
        if (SelectedObject is null)
            return null;
        var context = new Dictionary<string, string> { [SelectedObject.Type] = LogCorrelation.Format(SelectedObject.Id) };
        if (SelectedRun is not null)
            context[LogCorrelation.Run] = SelectedRun;
        return context;
    }
}
