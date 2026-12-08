using Kaimo_File_Server.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;

/// <summary>
/// Atomic manifest updates (see <see cref="UpdateManifestAsync"/>). A finishing push run and
/// "Run full check" both rewrite the manifest; each update is a compare-and-swap on the manifest
/// itself, retried on the value the other writer left behind.
/// </summary>
public sealed partial class SyncDefinitionRepository
{
    // The only concurrent writers are one run and full-check requests: a few retries are plenty.
    private const int MaxManifestUpdateAttempts = 5;

    public async Task UpdateManifestAsync(
        Guid syncDefinitionId,
        Func<string?, string?> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        for (int attempt = 1; ; attempt++)
        {
            if (await TryUpdateManifestAsync(syncDefinitionId, update, cancellationToken))
                return;
            if (attempt >= MaxManifestUpdateAttempts)
                throw new DbUpdateConcurrencyException(
                    $"The manifest of sync {syncDefinitionId} kept changing while it was being updated.");
        }
    }

    /// <summary>
    /// One compare-and-swap attempt. Compares the manifest only: the other runtime columns
    /// (progress, completion state) change constantly during a run and are no conflict.
    /// </summary>
    private async Task<bool> TryUpdateManifestAsync(
        Guid syncDefinitionId,
        Func<string?, string?> update,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var stored = await db.SyncDefinitionRuntimes.AsNoTracking()
            .Where(item => item.SyncDefinitionId == syncDefinitionId)
            .Select(item => new { item.LastSyncManifest })
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null)
            return await TryCreateRuntimeAsync(db, syncDefinitionId, update(null), cancellationToken);

        string? expected = stored.LastSyncManifest;
        string? next = update(expected);
        if (string.Equals(next, expected, StringComparison.Ordinal))
            return true;

        int updated = await db.SyncDefinitionRuntimes
            .Where(item => item.SyncDefinitionId == syncDefinitionId && item.LastSyncManifest == expected)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.LastSyncManifest, next)
                .SetProperty(item => item.UpdatedAtUtc, DateTime.UtcNow), cancellationToken);
        return updated > 0;
    }

    // A runtime row created by another writer in the meantime is updated on the next attempt.
    private async Task<bool> TryCreateRuntimeAsync(
        Persistence.ApplicationDbContext db,
        Guid syncDefinitionId,
        string? manifestJson,
        CancellationToken cancellationToken)
    {
        db.SyncDefinitionRuntimes.Add(new SyncDefinitionRuntime
        {
            SyncDefinitionId = syncDefinitionId,
            LastSyncManifest = manifestJson,
            UpdatedAtUtc = DateTime.UtcNow
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            await using var check = await dbFactory.CreateDbContextAsync(cancellationToken);
            if (!await check.SyncDefinitionRuntimes.AnyAsync(
                    item => item.SyncDefinitionId == syncDefinitionId, cancellationToken))
                throw;
            return false;
        }
    }
}
