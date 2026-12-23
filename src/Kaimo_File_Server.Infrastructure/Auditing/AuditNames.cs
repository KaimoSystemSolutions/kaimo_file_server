using System.Text.RegularExpressions;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Group = Kaimo_File_Server.Core.Domain.Identity.Group;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>Turns the ids of one save into the names they have at that moment.</summary>
internal sealed partial class AuditNames
{
    private sealed record Named(Guid Id, string Name);

    private readonly Dictionary<Guid, string> _names = [];
    private readonly HashSet<Guid> _groups = [];
    private readonly Dictionary<Guid, (Guid ShareId, string Path)> _files = [];

    public string Of(Guid id) => _names.GetValueOrDefault(id) ?? id.ToString();
    public bool IsGroup(Guid id) => _groups.Contains(id);

    /// <summary>"share/path" of a file or folder.</summary>
    public string OfFile(Guid fileMetadataId)
        => !_files.TryGetValue(fileMetadataId, out var file) ? fileMetadataId.ToString()
            : file.Path.Length == 0 ? Of(file.ShareId) : $"{Of(file.ShareId)}/{file.Path}";

    /// <summary>Replaces every id that stands alone in the text; one inside a path stays.</summary>
    public string In(string text) => Id().Replace(text, match => Of(Guid.Parse(match.Value)));

    /// <summary>An object this save works with; a new one cannot be found in the database yet.</summary>
    public void Know(object entity, Guid id, string? name)
    {
        if (name is not null)
            _names[id] = name;
        if (entity is Group)
            _groups.Add(id);
    }

    public async Task LoadAsync(
        ApplicationDbContext db, IEnumerable<Guid> ids, IEnumerable<string> texts, IReadOnlyCollection<Guid> files, CancellationToken ct)
    {
        foreach (var tracked in db.ChangeTracker.Entries<FileMetadata>())
            _files[tracked.Entity.Id] = (tracked.Entity.ShareId, tracked.Entity.Path);
        var unknownFiles = files.Where(id => !_files.ContainsKey(id)).ToList();
        if (unknownFiles.Count > 0)
            foreach (var file in await db.FileMetadata.Where(f => unknownFiles.Contains(f.Id))
                         .Select(f => new { f.Id, f.ShareId, f.Path }).ToListAsync(ct).ConfigureAwait(false))
                _files[file.Id] = (file.ShareId, file.Path);

        var missing = ids.Concat(texts.SelectMany(text => Id().Matches(text).Select(match => Guid.Parse(match.Value))))
            .Concat(files.Where(_files.ContainsKey).Select(id => _files[id].ShareId))
            .Where(id => id != Guid.Empty && !_names.ContainsKey(id)).ToHashSet();

        // One small key lookup per table until every id is known; most changes need one or two.
        (IQueryable<Named> Rows, bool Groups)[] tables =
        [
            (db.Users.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Username)), false),
            (db.Groups.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), true),
            (db.Roles.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
            (db.Departments.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
            (db.ShareDefinitions.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
            (db.StorageConnections.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
            (db.CloudAccessShares.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
            (db.BackupRepositories.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
            (db.BackupJobs.Where(x => missing.Contains(x.Id)).Select(x => new Named(x.Id, x.Name)), false),
        ];
        foreach (var (rows, groups) in tables)
        {
            if (missing.Count == 0)
                break;
            foreach (var found in await rows.ToListAsync(ct).ConfigureAwait(false))
            {
                _names[found.Id] = found.Name;
                missing.Remove(found.Id);
                if (groups)
                    _groups.Add(found.Id);
            }
        }
    }

    [GeneratedRegex(@"(?<![\w/\\-])[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}(?![\w/\\-])")]
    private static partial Regex Id();
}
