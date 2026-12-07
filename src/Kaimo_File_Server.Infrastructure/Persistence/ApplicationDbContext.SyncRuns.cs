using Kaimo_File_Server.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Persistence;

public partial class ApplicationDbContext
{
    public DbSet<SyncRun> SyncRuns { get; set; }
    public DbSet<SyncRunItem> SyncRunItems { get; set; }

    /// <summary>
    /// Per-run change history of syncs. No foreign key to <c>sync_definitions</c>: the history
    /// must survive editing and deleting the sync.
    /// </summary>
    private static void ConfigureSyncRuns(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SyncRun>(entity =>
        {
            entity.ToTable("sync_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasConversion<int>();
            entity.Property(x => x.Status).HasConversion<int>();
            entity.Property(x => x.Mode).HasConversion<int>();
            entity.Property(x => x.ErrorCode).HasMaxLength(200);
            entity.Property(x => x.DisplayName).IsRequired().HasMaxLength(200);
            entity.Property(x => x.LocalPath).IsRequired().HasMaxLength(2000);
            entity.Property(x => x.RemotePath).IsRequired().HasMaxLength(2000);
            entity.Property(x => x.ConnectionName).IsRequired().HasMaxLength(200);
            entity.Property(x => x.ProviderId).IsRequired().HasMaxLength(100);
            entity.Ignore(x => x.TotalChanges);
            entity.HasIndex(x => new { x.SyncDefinitionId, x.StartedAtUtc }).IsDescending(false, true);
            // Retention deletes by age across all syncs.
            entity.HasIndex(x => x.StartedAtUtc);
        });

        modelBuilder.Entity<SyncRunItem>(entity =>
        {
            entity.ToTable("sync_run_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.Property(x => x.Path).IsRequired().HasMaxLength(2000);
            entity.Property(x => x.OldPath).HasMaxLength(2000);
            entity.Property(x => x.Action).HasConversion<int>();
            entity.Property(x => x.Direction).HasConversion<int?>();
            entity.Property(x => x.MoveConfidence).HasConversion<int?>();
            entity.Property(x => x.FailureOperation).HasConversion<int?>();
            entity.Property(x => x.Reason).HasMaxLength(500);
            entity.HasIndex(x => new { x.RunId, x.Path });
            entity.HasIndex(x => new { x.SyncDefinitionId, x.Path, x.RunId });
            entity.HasOne<SyncRun>().WithMany().HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
