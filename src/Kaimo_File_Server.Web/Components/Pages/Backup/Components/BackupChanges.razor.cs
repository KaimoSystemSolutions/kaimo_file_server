using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Web.Components.ViewModels.Backup;
using Microsoft.AspNetCore.Components;

namespace Kaimo_File_Server.Web.Components.Pages.Backup.Components;

/// <summary>
/// State of the changes view: filters, folded folders, sort order and the selected row. The rows
/// are built by <see cref="BackupChangeTree"/> and only again when the comparison or this state
/// changes, so a re-render of the page stays cheap with thousands of changes.
/// </summary>
public partial class BackupChanges
{
    /// <summary>Opens the restore dialog for the selection of the content view (BackupRestore).</summary>
    [Parameter] public EventCallback OnRestore { get; set; }

    // The comparison finishes after this component rendered its spinner; it has no parameters
    // that change with it, so only the view model's announcement re-renders it.
    protected override void OnInitialized() => VM.Changed += Refresh;
    private void Refresh() => _ = InvokeAsync(StateHasChanged);

    // Leaving the view (another tab) stops a comparison nobody waits for any more.
    public void Dispose()
    {
        VM.Changed -= Refresh;
        VM.CancelChanges();
    }

    private readonly HashSet<BackupChangeKind> _kinds = [];
    private readonly Dictionary<string, bool> _collapsed = new(StringComparer.Ordinal);
    private string _query = string.Empty;
    private BackupChangeColumn? _sortColumn;
    private bool _sortDescending;
    private BackupChangeRow? _selected;

    private BackupChangeSet? _builtFor;
    private BackupChangeRow[] _rows = [];
    private bool _dirty = true;

    /// <summary>
    /// The rows of the shown comparison. Another comparison (backup point or base) starts with its
    /// own folding and no selection; the filters stay.
    /// </summary>
    private BackupChangeRow[] RowsOf(BackupChangeSet changes)
    {
        if (!ReferenceEquals(changes, _builtFor))
        {
            _builtFor = changes;
            _collapsed.Clear();
            _selected = null;
            _dirty = true;
        }
        if (_dirty)
        {
            _rows = BackupChangeTree.Build(changes.Items,
                new BackupChangeTreeQuery(_kinds, _query, _collapsed, _sortColumn, _sortDescending), VM.DisplayPath);
            _dirty = false;
        }
        return _rows;
    }

    private void ToggleKind(BackupChangeKind kind)
    {
        if (!_kinds.Remove(kind))
            _kinds.Add(kind);
        _dirty = true;
    }

    // A search opens every folder with a match, whatever was folded before.
    private void OnQueryChanged()
    {
        _collapsed.Clear();
        _dirty = true;
    }

    private void Toggle(BackupChangeRow row)
    {
        _collapsed[row.Path] = !row.IsCollapsed;
        _dirty = true;
    }

    private void Sort(BackupChangeColumn column)
    {
        (_sortColumn, _sortDescending) = BackupChangeTree.NextSort(_sortColumn, _sortDescending, column);
        _dirty = true;
    }

    private void Select(BackupChangeRow row) => _selected = row;

    private bool IsRemoved => _selected?.Change?.Kind == BackupChangeKind.Removed;

    /// <summary>
    /// The selected entry as the content view opens it. A folder that only holds changes is
    /// opened in the selected backup point, where it exists with its changed content.
    /// </summary>
    private BackupChange? SelectedChange
        => _selected is null ? null : _selected.Change ?? new BackupChange(_selected.Path, BackupChangeKind.Modified, true);

    private async Task ShowInContentAsync()
    {
        if (SelectedChange is { } change)
            await VM.ShowChangeInContentAsync(change);
    }

    private void Download()
    {
        if (SelectedChange is { } change && VM.CreateChangeDownloadUrl(Nav.BaseUri, change) is { } url)
            Nav.NavigateTo(url, forceLoad: true);
    }

    /// <summary>
    /// The restore dialog works on the content view's selection, so the entry is opened there
    /// first. Only a found entry opens the dialog: an empty selection would restore its whole folder.
    /// </summary>
    private async Task RestoreAsync()
    {
        if (SelectedChange is { } change && await VM.ShowChangeInContentAsync(change) && VM.SelectedEntries.Count == 1)
            await OnRestore.InvokeAsync();
    }

    private static int Count(BackupChangeSet changes, BackupChangeKind kind) => kind switch
    {
        BackupChangeKind.Added => changes.Added,
        BackupChangeKind.Removed => changes.Removed,
        _ => changes.Modified,
    };

    /// <summary>No row to show: nothing changed, or the filter matches none, of the listed changes only when truncated.</summary>
    internal static string NoRowsText(BackupChangeSet changes)
        => changes.Items.Count == 0 ? R("Web_Backup_Changes_None")
            : changes.Truncated ? string.Format(R("Web_Backup_Changes_NoMatchTruncated"), changes.Items.Count)
            : R("Web_Backup_Changes_NoMatch");

    private async Task SelectBaseAsync(string? snapshotId)
    {
        if (!string.IsNullOrEmpty(snapshotId))
            await VM.SelectChangeBaseAsync(snapshotId);
    }

    private string BaseLabel(BackupPointView point)
        => DateFmt.FormatDateTime(point.TimeUtc) + (point.JobName is null ? "" : ", " + point.JobName);

    private static string KindLabel(BackupChangeKind kind) => R("Web_Backup_Changes_" + kind);

    private static string R(string key) => BackupViewModel.R(key);
}
