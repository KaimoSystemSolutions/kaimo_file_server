using Kaimo_File_Server.Core.Domain.Auditing;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Persistence;

public partial class ApplicationDbContext
{
    public DbSet<AuditEntry> AuditEntries { get; set; }

    /// <summary>
    /// Append-only audit log. No foreign keys: entries must outlive the users and objects they name.
    /// The only index is the time order, which every query and the retention use; actor and target are
    /// matched by a part of their name, which an index on those columns could not serve anyway.
    /// </summary>
    private static void ConfigureAudit(ModelBuilder modelBuilder)
        => modelBuilder.Entity<AuditEntry>(entity =>
        {
            entity.ToTable("audit_entries");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.Property(x => x.ActorName).HasMaxLength(AuditEntry.MaxActorNameLength);
            entity.Property(x => x.Channel).HasConversion<int?>();
            entity.Property(x => x.Action).HasConversion<int>();
            entity.Property(x => x.TargetType).HasConversion<int>();
            entity.Property(x => x.TargetId).HasMaxLength(AuditEntry.MaxTargetIdLength);
            entity.Property(x => x.TargetName).IsRequired().HasMaxLength(AuditEntry.MaxTargetNameLength);
            entity.Property(x => x.Before).HasMaxLength(AuditEntry.MaxValueLength);
            entity.Property(x => x.After).HasMaxLength(AuditEntry.MaxValueLength);
            entity.HasIndex(x => new { x.AtUtc, x.Id });
        });
}
