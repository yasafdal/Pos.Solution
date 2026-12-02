using Microsoft.EntityFrameworkCore;
using POS.Shared.Constants;

namespace POS.Api.Models;

public partial class PosDbContext
{
    public DbSet<OutletBusinessDay> OutletBusinessDays => Set<OutletBusinessDay>();
    public DbSet<OutletBusinessDayAuditLog> OutletBusinessDayAuditLogs => Set<OutletBusinessDayAuditLog>();
    public DbSet<TerminalSyncStatus> TerminalSyncStatuses => Set<TerminalSyncStatus>();

    private static void ConfigureBusinessDays(ModelBuilder model)
    {
        model.Entity<OutletBusinessDay>(e =>
        {
            e.ToTable("OutletBusinessDays");
            e.HasKey(x => x.BusinessDayId);
            e.HasIndex(x => new { x.OutletId, x.BusinessDate }).IsUnique().HasDatabaseName("UX_OutletBusinessDays_Outlet_Date");
            e.HasIndex(x => x.OutletId).IsUnique().HasFilter("\"Status\" = 'OPEN'").HasDatabaseName("UX_OutletBusinessDays_OneOpenPerOutlet");
            e.HasIndex(x => x.Status).HasDatabaseName("IX_OutletBusinessDays_Status");
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.ClosedBy).HasMaxLength(450);
            e.Property(x => x.CloseExceptionReason).HasMaxLength(1000);
            e.HasOne<Outlet>().WithMany().HasForeignKey(x => x.OutletId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<OutletBusinessDayAuditLog>(e =>
        {
            e.ToTable("OutletBusinessDayAuditLogs");
            e.HasKey(x => x.AuditId);
            e.HasIndex(x => new { x.BusinessDayId, x.CreatedAtUtc }).HasDatabaseName("IX_OutletBusinessDayAuditLogs_Day");
            e.Property(x => x.Action).HasMaxLength(30).IsRequired();
            e.Property(x => x.PerformedBy).HasMaxLength(450).IsRequired();
            e.Property(x => x.Detail).HasMaxLength(2000);
            e.HasOne<OutletBusinessDay>().WithMany().HasForeignKey(x => x.BusinessDayId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<TerminalSyncStatus>(e =>
        {
            e.ToTable("TerminalSyncStatuses");
            e.HasKey(x => x.TerminalId);
            e.Property(x => x.TerminalId).ValueGeneratedNever();
            e.HasOne<Terminal>().WithOne().HasForeignKey<TerminalSyncStatus>(x => x.TerminalId).OnDelete(DeleteBehavior.Cascade);
        });
        foreach (var type in new[] { typeof(OutletBusinessDay), typeof(OutletBusinessDayAuditLog), typeof(TerminalSyncStatus) })
            foreach (var p in model.Entity(type).Metadata.GetProperties().Where(x => x.ClrType == typeof(DateTime) || x.ClrType == typeof(DateTime?)))
                p.SetColumnType("timestamp without time zone");
    }

    // Raw-SQL bypasses this; PostgreSQL triggers in Migrations/BusinessDays.sql enforce the same rule at the database.
    private void EnsureImmutableBusinessDays()
    {
        if (ChangeTracker.Entries().Any(e =>
                e.State is EntityState.Modified or EntityState.Deleted &&
                (e.Entity is OutletBusinessDayAuditLog ||
                 (e.Entity is OutletBusinessDay && Equals(e.OriginalValues[nameof(OutletBusinessDay.Status)], BusinessDayStatuses.Closed)))))
            throw new InvalidOperationException("Closed business days and business-day audit entries are immutable.");
    }
}
