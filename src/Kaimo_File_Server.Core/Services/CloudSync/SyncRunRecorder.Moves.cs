using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Core.Services.CloudSync;

// Guessed moves: paired in the writer once the run is over, never during the sync.
public sealed partial class SyncRunRecorder
{
    private async Task PairMovesAsync(List<SyncRunItem> candidates)
    {
        if (!candidates.Any(row => row.Action == SyncRunAction.Deleted))
            return;
        var result = SyncMovePairing.Pair(candidates, _previousManifest?.Paths);
        if (result.Remove.Count == 0 && result.Add.Count == 0)
            return;
        long[] removeIds = result.Remove.Select(row => row.Id).ToArray();
        if (!await TryStoreAsync(() => _store.ReplaceItemsAsync(removeIds, result.Add), "store guessed moves"))
            return;

        // Transferred bytes stay: the engine really copied the data again.
        foreach (var row in result.Remove)
            AdjustCounter(row, -1);
        foreach (var row in result.Add)
            AdjustCounter(row, +1);
    }

    private void AdjustCounter(SyncRunItem row, int delta)
    {
        bool toLocal = row.Direction == SyncRunDirection.ToLocal;
        switch (row.Action)
        {
            case SyncRunAction.Created when toLocal: _run.CreatedToLocal += delta; break;
            case SyncRunAction.Created: _run.CreatedToRemote += delta; break;
            case SyncRunAction.Deleted when toLocal: _run.DeletedLocal += delta; break;
            case SyncRunAction.Deleted: _run.DeletedRemote += delta; break;
            case SyncRunAction.Moved: _run.MovedGuessed += delta; break;
        }
    }
}
