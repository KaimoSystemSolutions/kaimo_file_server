using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// Records every administrative change (permissions, accounts, configuration) in the audit log,
/// whichever page, API or service makes it. The entries are inserted by the same SaveChanges as the
/// change, so neither can be stored without the other. What is audited: <see cref="AuditedEntities"/>;
/// who did it: <see cref="AuditActor"/>.
/// </summary>
/// <remarks>
/// Bulk statements (<c>ExecuteUpdate</c>, <c>ExecuteDelete</c>) bypass it: write audited data through
/// tracked entities. Saves that touch no audited entity, such as file metadata, only pay for a look
/// at the types of the tracked entities.
/// </remarks>
public sealed class AdminAuditInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        RecordAsync(eventData.Context, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await RecordAsync(eventData.Context, cancellationToken).ConfigureAwait(false);
        return result;
    }

    // The caller may correct its data and save again on the same context; that records anew.
    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Discard(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => Discard(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    private static void Discard(DbContext? context)
    {
        foreach (var entry in context?.ChangeTracker.Entries<AuditEntry>().Where(e => e.State == EntityState.Added).ToList() ?? [])
            entry.State = EntityState.Detached;
    }

    private static async Task RecordAsync(DbContext? context, CancellationToken ct)
    {
        if (context is not ApplicationDbContext db)
            return;

        // Off while looking: with it, merely listing the entries compares every tracked entity.
        var detectChanges = db.ChangeTracker.AutoDetectChangesEnabled;
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            if (!db.ChangeTracker.Entries().Any(entry => AuditedEntities.IsAudited(entry.Metadata.ClrType)))
                return;
            if (detectChanges)
                db.ChangeTracker.DetectChanges();
            db.AuditEntries.AddRange(await new Collector(db, AuditActor.Current).CollectAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = detectChanges;
        }
    }

    /// <summary>Builds the entries of one save: first gathers what changed, then names it.</summary>
    private sealed class Collector(ApplicationDbContext db, AuditActor? actor)
    {
        private sealed record Event(AuditAction Action, AuditTargetType Target, Guid TargetId, AuditValues? Before = null, AuditValues? After = null)
        {
            /// <summary>Set for objects; links only know the id of theirs.</summary>
            public string? TargetName { get; init; }
        }

        private readonly List<Event> _events = [];
        private readonly AuditNames _names = new();
        private readonly HashSet<Guid> _deleted = [];

        public async Task<List<AuditEntry>> CollectAsync(CancellationToken ct)
        {
            var changed = db.ChangeTracker.Entries()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
            foreach (var entry in db.ChangeTracker.Entries())
                if (AuditedEntities.Objects.TryGetValue(entry.Metadata.ClrType, out var known))
                    _names.Know(entry.Entity, (Guid)entry.CurrentValues["Id"]!, known.Name(Reader(entry.CurrentValues)));
            _deleted.UnionWith(changed.Where(entry => entry.State == EntityState.Deleted && entry.Metadata.FindProperty("Id")?.ClrType == typeof(Guid))
                .Select(entry => (Guid)entry.CurrentValues["Id"]!));

            foreach (var entry in changed)
            {
                if (AuditedEntities.Objects.TryGetValue(entry.Metadata.ClrType, out var audited))
                    await AddObjectAsync(audited, entry, ct).ConfigureAwait(false);
                else if (entry.Entity is ConfigSetting)
                    await AddSettingAsync(entry, ct).ConfigureAwait(false);
            }
            AddSecondFactors(changed);
            foreach (var group in changed.GroupBy(entry => entry.Metadata.ClrType))
                if (AuditedEntities.Relations.TryGetValue(group.Key, out var relation))
                    await AddLinksAsync(relation, group, ct).ConfigureAwait(false);

            if (_events.Count == 0)
                return [];
            await _names.LoadAsync(db,
                _events.Where(e => e.TargetName is null && e.Target != AuditTargetType.FileOrFolder).Select(e => e.TargetId),
                _events.SelectMany(e => (e.Before?.Texts ?? []).Concat(e.After?.Texts ?? [])),
                _events.Where(e => e.Target == AuditTargetType.FileOrFolder).Select(e => e.TargetId).ToHashSet(), ct).ConfigureAwait(false);
            return _events.Select(ToEntry).ToList();
        }

        private async Task AddObjectAsync(AuditedObject audited, EntityEntry entry, CancellationToken ct)
        {
            var current = Reader(entry.CurrentValues);
            if (!audited.Applies(current))
                return;
            var stored = await StoredAsync(entry, ct).ConfigureAwait(false);
            var id = (Guid)current("Id")!;
            var name = audited.Name(current) ?? id.ToString();

            var before = stored is null ? new AuditValues() : Values(audited, stored);
            var after = entry.State == EntityState.Deleted ? new AuditValues() : Values(audited, current);
            if (entry.State == EntityState.Modified)
                AuditValues.KeepDifferences(before, after);

            // Nobody changed anything if only a secret differs without a user: the server renewed a token.
            var renewal = actor is null && entry.State == EntityState.Modified && before.OnlyMasked && after.OnlyMasked;
            if (!renewal && !(before.IsEmpty && after.IsEmpty))
                _events.Add(new Event(entry.State switch
                {
                    EntityState.Added => AuditAction.Created,
                    EntityState.Deleted => AuditAction.Deleted,
                    _ => AuditAction.Changed,
                }, audited.Target, id, before, after) { TargetName = name });

            if (entry is { Entity: User, State: EntityState.Modified } && stored is not null)
            {
                if (!Equals(stored("PasswordHash"), current("PasswordHash")))
                    _events.Add(new Event(AuditAction.PasswordChanged, audited.Target, id) { TargetName = name });
                if (current("SmbUnlockRequestedAtUtc") is DateTime requested && !Equals(stored("SmbUnlockRequestedAtUtc"), requested))
                    _events.Add(new Event(AuditAction.SmbLockLifted, audited.Target, id) { TargetName = name });
            }
        }

        private static AuditValues Values(AuditedObject audited, ColumnReader column)
        {
            var values = new AuditValues();
            foreach (var property in audited.Shown)
            {
                if (property.EndsWith("Json", StringComparison.Ordinal))
                    values.AddJsonText(property, column(property) as string);
                else if (property == nameof(Core.Domain.Department.Department.DefaultFilePermission))
                    values.Add(property, column(property) is long bits ? (FilePermission)bits : null);
                else
                    values.Add(property, column(property));
            }
            foreach (var property in audited.Masked)
                values.Add(property, column(property), masked: true);
            return values;
        }

        /// <summary>
        /// Settings are audited only when a user changes them. Without one it is state the server
        /// keeps for itself (heartbeats, cursors), which would flood the log.
        /// </summary>
        private async Task AddSettingAsync(EntityEntry entry, CancellationToken ct)
        {
            var key = (string)entry.CurrentValues[nameof(ConfigSetting.Key)]!;
            if (actor is null || AuditedEntities.IsRuntimeState(key))
                return;
            var stored = await StoredAsync(entry, ct).ConfigureAwait(false);
            var (before, after) = (new AuditValues(), new AuditValues());
            before.AddSetting(key, ((ConfigSetting)entry.Entity).Previous ?? stored?.Invoke(nameof(ConfigSetting.Value)) as string);
            if (entry.State != EntityState.Deleted)
                after.AddSetting(key, entry.CurrentValues[nameof(ConfigSetting.Value)] as string);
            AuditValues.KeepDifferences(before, after);
            if (!before.IsEmpty || !after.IsEmpty)
                _events.Add(new Event(AuditAction.Changed, AuditTargetType.Setting, Guid.Empty, before, after) { TargetName = key });
        }

        private void AddSecondFactors(List<EntityEntry> changed)
        {
            var enabled = new HashSet<Guid>();
            foreach (var entry in changed.Where(entry => entry.Entity is UserSecondFactor))
            {
                var factor = (UserSecondFactor)entry.Entity;
                var wasConfirmed = entry.State != EntityState.Added && entry.OriginalValues[nameof(UserSecondFactor.ConfirmedAtUtc)] is not null;
                if (entry.State == EntityState.Deleted ? !wasConfirmed : wasConfirmed || factor.ConfirmedAtUtc is null)
                    continue;
                if (entry.State != EntityState.Deleted)
                    enabled.Add(factor.UserId);
                _events.Add(new Event(entry.State == EntityState.Deleted ? AuditAction.SecondFactorRemoved : AuditAction.SecondFactorEnabled,
                    AuditTargetType.User, factor.UserId));
            }
            // The first set of codes comes with the factor itself.
            _events.AddRange(changed.Where(entry => entry is { Entity: UserRecoveryCode, State: EntityState.Added })
                .Select(entry => ((UserRecoveryCode)entry.Entity).UserId).Distinct().Where(userId => !enabled.Contains(userId))
                .Select(userId => new Event(AuditAction.RecoveryCodesRenewed, AuditTargetType.User, userId)));
        }

        /// <summary>
        /// Many callers replace all rows of an object, so only the balance counts: a row that was
        /// removed and added again is no event, one that came back different is a change.
        /// </summary>
        private async Task AddLinksAsync(AuditedRelation relation, IEnumerable<EntityEntry> entries, CancellationToken ct)
        {
            var (removed, added) = (new List<AuditedLink>(), new List<AuditedLink>());
            foreach (var entry in entries)
            {
                if (await StoredAsync(entry, ct).ConfigureAwait(false) is { } stored)
                    removed.Add(relation.Read(stored));
                if (entry.State != EntityState.Deleted)
                    added.Add(relation.Read(Reader(entry.CurrentValues)));
            }

            var before = removed.ToLookup(link => (link.TargetId, link.Subject));
            var after = added.ToLookup(link => (link.TargetId, link.Subject));
            foreach (var key in before.Concat(after).Select(group => group.Key).Distinct())
            {
                // The links of a deleted object go with it.
                if (_deleted.Contains(key.TargetId))
                    continue;
                var (gone, came) = (before[key].ToList(), after[key].ToList());
                foreach (var link in gone.ToList())
                    if (came.Remove(link))
                        gone.Remove(link);
                for (var i = 0; i < Math.Max(gone.Count, came.Count); i++)
                {
                    var (old, now) = (gone.ElementAtOrDefault(i), came.ElementAtOrDefault(i));
                    var action = old is null ? relation.Added : now is null ? relation.Removed : relation.Changed;
                    _events.Add(new Event(action, (now ?? old)!.Target, key.TargetId, Text(old), Text(now)));
                }
            }
        }

        private static AuditValues? Text(AuditedLink? link)
        {
            if (link is null)
                return null;
            var values = new AuditValues();
            values.Add("", link.Text);
            return values;
        }

        /// <summary>
        /// The row before this save. Read from the database for a change, because most repositories
        /// attach an edited object as a whole, and EF then takes its new values for the original ones.
        /// </summary>
        private static async Task<ColumnReader?> StoredAsync(EntityEntry entry, CancellationToken ct) => entry.State switch
        {
            EntityState.Added => null,
            EntityState.Deleted => Reader(entry.OriginalValues),
            _ => Reader(await entry.GetDatabaseValuesAsync(ct).ConfigureAwait(false) ?? entry.OriginalValues),
        };

        private static ColumnReader Reader(PropertyValues values) => property => values[property];

        private AuditEntry ToEntry(Event e) => new()
        {
            ActorUserId = actor?.UserId,
            ActorName = actor?.UserName,
            Channel = actor?.Channel,
            CorrelationId = actor?.CorrelationId,
            Action = e.Action,
            TargetType = e.Target == AuditTargetType.User && _names.IsGroup(e.TargetId) ? AuditTargetType.Group : e.Target,
            TargetId = e.Target == AuditTargetType.Setting ? e.TargetName : e.TargetId.ToString(),
            TargetName = e.TargetName ?? (e.Target == AuditTargetType.FileOrFolder ? _names.OfFile(e.TargetId) : _names.Of(e.TargetId)),
            Before = e.Before?.Render(_names.In),
            After = e.After?.Render(_names.In),
        };
    }
}
