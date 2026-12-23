using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Repositories.Files;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Repositories.Files;

/// <summary>
/// EF Core implementation of <see cref="ISearchExclusionRepository"/>. Stored paths are exact (like
/// ACL paths), so renames and deletes match them exactly; the search itself matches
/// case-insensitively (see <see cref="SearchExclusionSet"/>).
/// </summary>
public sealed class SearchExclusionRepository(IDbContextFactory<ApplicationDbContext> dbFactory)
    : ISearchExclusionRepository
{
    public async Task<SearchExclusionSet> GetSetForUserAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entries = await db.SearchExclusions.AsNoTracking()
            .Where(e => e.UserId == null || e.UserId == userId)
            .Join(db.ShareDefinitions, e => e.ShareId, s => s.Id,
                (e, s) => new SearchExclusionEntry(e.Id, e.ShareId, s.Name, e.Path, e.IsDirectory, e.UserId == null))
            .ToListAsync(ct);
        var hideBin = await db.Users.Where(u => u.Id == userId)
            .Select(u => (bool?)u.SearchHidesRecycleBin).FirstOrDefaultAsync(ct) ?? true;
        return new SearchExclusionSet(entries, hideBin);
    }

    public async Task<List<SearchExclusion>> ListOwnAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SearchExclusions.AsNoTracking().Where(e => e.UserId == userId).ToListAsync(ct);
    }

    public async Task<List<SearchExclusion>> ListForEveryoneAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SearchExclusions.AsNoTracking().Where(e => e.UserId == null).ToListAsync(ct);
    }

    public async Task<List<SearchExclusion>> ListCoveringAsync(
        Guid userId, Guid shareId, string path, CancellationToken ct = default)
    {
        // Case-insensitive like the search itself (SearchExclusionSet.Covers), so the Properties
        // dialog names every entry that hides the item.
        var hierarchy = ShareRelativePath.BuildHierarchy(path).Select(p => p.ToLowerInvariant()).ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SearchExclusions.AsNoTracking()
            .Where(e => e.ShareId == shareId && (e.UserId == null || e.UserId == userId)
                        && hierarchy.Contains(e.Path.ToLower()))
            .ToListAsync(ct);
    }

    public async Task<int> CountOwnAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.SearchExclusions.CountAsync(e => e.UserId == userId, ct);
    }

    public async Task<bool> AddAsync(SearchExclusion entry, CancellationToken ct = default)
    {
        entry.Path = ShareRelativePath.Normalize(entry.Path);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await ExistsAsync(db, entry, ct))
            return false;
        db.SearchExclusions.Add(entry);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // A simultaneous request stored the same entry first; the unique index stopped this one.
            if (await ExistsAsync(db, entry, ct))
                return false;
            throw;
        }
    }

    private static Task<bool> ExistsAsync(ApplicationDbContext db, SearchExclusion entry, CancellationToken ct)
        => db.SearchExclusions.AnyAsync(
            e => e.ShareId == entry.ShareId && e.UserId == entry.UserId && e.Path == entry.Path, ct);

    public async Task<bool> RemoveAsync(Guid shareId, string path, Guid? userId, CancellationToken ct = default)
    {
        var normalized = ShareRelativePath.Normalize(path);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Tracked, not a bulk statement: only SaveChanges is audited.
        db.SearchExclusions.RemoveRange(await db.SearchExclusions
            .Where(e => e.ShareId == shareId && e.UserId == userId && e.Path == normalized)
            .ToListAsync(ct));
        return await db.SaveChangesAsync(ct) > 0;
    }

    public async Task RenamePathAsync(Guid shareId, string oldPath, string newPath)
    {
        var oldNormalized = ShareRelativePath.Normalize(oldPath);
        var newNormalized = ShareRelativePath.Normalize(newPath);
        if (oldNormalized.Length == 0 || oldNormalized == newNormalized)
            return;

        await using var db = await dbFactory.CreateDbContextAsync();
        var moved = await Below(db, shareId, oldNormalized).ToListAsync();
        if (moved.Count == 0)
            return;

        var targets = moved.Select(e => ShareRelativePath.ReplacePrefix(oldNormalized, newNormalized, e.Path)).ToList();
        var existing = await db.SearchExclusions.AsNoTracking()
            .Where(e => e.ShareId == shareId && targets.Contains(e.Path))
            .Select(e => new { e.Path, e.UserId })
            .ToListAsync();

        for (int i = 0; i < moved.Count; i++)
        {
            // The owner already hides the target path: keep that entry, drop the moved one.
            if (existing.Any(x => x.Path == targets[i] && x.UserId == moved[i].UserId))
                db.SearchExclusions.Remove(moved[i]);
            else
                moved[i].Path = targets[i];
        }
        await db.SaveChangesAsync();
    }

    public async Task DeletePathAsync(Guid shareId, string path)
    {
        var normalized = ShareRelativePath.Normalize(path);
        if (normalized.Length == 0)
            return;
        await using var db = await dbFactory.CreateDbContextAsync();
        // Tracked, not a bulk statement: only SaveChanges is audited.
        db.SearchExclusions.RemoveRange(await Below(db, shareId, normalized).ToListAsync());
        await db.SaveChangesAsync();
    }

    public async Task<bool> GetHidesRecycleBinAsync(Guid userId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.Where(u => u.Id == userId)
            .Select(u => (bool?)u.SearchHidesRecycleBin).FirstOrDefaultAsync(ct) ?? true;
    }

    public async Task SetHidesRecycleBinAsync(Guid userId, bool hide, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.SearchHidesRecycleBin, hide), ct);
    }

    /// <summary>Entries on <paramref name="path"/> and below (not siblings sharing its prefix).</summary>
    private static IQueryable<SearchExclusion> Below(ApplicationDbContext db, Guid shareId, string path)
    {
        var prefix = path + "/";
        return db.SearchExclusions.Where(e => e.ShareId == shareId && (e.Path == path || e.Path.StartsWith(prefix)));
    }
}
