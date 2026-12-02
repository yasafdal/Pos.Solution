using Microsoft.EntityFrameworkCore;

namespace POS.Api.Models;

public partial class PosDbContext
{
    public DbSet<AdvanceOrder> AdvanceOrders => Set<AdvanceOrder>();
    public DbSet<AdvanceOrderPayment> AdvanceOrderPayments => Set<AdvanceOrderPayment>();
    public DbSet<AdvanceOrderAuditLog> AdvanceOrderAuditLogs => Set<AdvanceOrderAuditLog>();

    private static void ConfigureAdvanceOrders(ModelBuilder model)
    {
        model.Entity<AdvanceOrder>(e =>
        {
            e.ToTable("AdvanceOrders");
            e.HasKey(x => x.AdvanceOrderId);
            e.HasIndex(x => x.ReferenceNumber).IsUnique();
            e.HasIndex(x => x.SaleTransactionId).IsUnique().HasFilter("\"SaleTransactionId\" IS NOT NULL");
            e.HasIndex(x => new { x.BranchId, x.PaymentStatus, x.FulfillmentStatus });
            e.Property(x => x.TotalAmount).HasPrecision(18, 2);
            e.Property(x => x.AmountPaid).HasPrecision(18, 2);
        });
        model.Entity<AdvanceOrderPayment>(e =>
        {
            e.ToTable("AdvanceOrderPayments");
            e.HasKey(x => x.PaymentId);
            e.HasIndex(x => new { x.AdvanceOrderId, x.PaidAt });
            e.HasIndex(x => new { x.PaidAt, x.TerminalId });
            e.HasIndex(x => x.ShiftId);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.TenderedAmount).HasPrecision(18, 2);
            e.Property(x => x.ChangeAmount).HasPrecision(18, 2);
            e.HasOne(x => x.AdvanceOrder).WithMany(x => x.Payments).HasForeignKey(x => x.AdvanceOrderId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<AdvanceOrderAuditLog>(e =>
        {
            e.ToTable("AdvanceOrderAuditLogs");
            e.HasKey(x => x.AuditId);
            e.HasIndex(x => new { x.AdvanceOrderId, x.CreatedAt });
        });
        foreach (var type in new[] { typeof(AdvanceOrder), typeof(AdvanceOrderPayment), typeof(AdvanceOrderAuditLog) })
            foreach (var p in model.Entity(type).Metadata.GetProperties().Where(x => x.ClrType == typeof(DateTime) || x.ClrType == typeof(DateTime?)))
                p.SetColumnType("timestamp without time zone");
    }

    private void EnsureAppendOnlyAdvanceOrderLedger()
    {
        if (ChangeTracker.Entries().Any(e => e.Entity is AdvanceOrderPayment or AdvanceOrderAuditLog &&
            e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Advance order payments and audit entries are append-only.");
    }
}
