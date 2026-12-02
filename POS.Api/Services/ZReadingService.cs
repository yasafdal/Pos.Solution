using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using POS.Api.Models;
using POS.Shared.Models;

namespace POS.Api.Services;

public partial class ZReadingService(PosDbContext db, IConfiguration configuration)
{
    public bool Enabled => configuration.GetValue<bool>("ZReading:Enabled");

    private void RequireEnabled()
    {
        if (!Enabled) throw new ZReadingException(409, "Z-Reading is disabled; deploy and explicitly configure it first.");
    }

    /// <summary>
    /// Idempotently provisions the initial ZReadingTerminalStates baseline row for a terminal
    /// if none exists yet. Uses the earliest shift/order Business Date on the terminal (or
    /// the current Manila Business Date when no historical activity exists) with 0.00 opening
    /// accumulated gross sales. Never modifies an existing baseline row.
    /// </summary>
    public static async Task<ZReadingTerminalState?> EnsureTerminalBaselineProvisionedAsync(
        PosDbContext db,
        int terminalId,
        string? configuredBy = null,
        DateTime? candidateTimestampUtc = null,
        DateOnly? requestedBusinessDate = null,
        CancellationToken ct = default)
    {
        if (terminalId <= 0) return null;

        var existing = await db.ZReadingTerminalStates
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.TerminalId == terminalId, ct);
        if (existing != null) return existing;

        var terminal = await db.Terminals
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.TerminalId == terminalId, ct);
        if (terminal == null || !terminal.IsActive) return null;

        var candidateDates = new List<DateOnly>();

        var minShiftOpenedAt = await db.CashDrawerShifts
            .AsNoTracking()
            .Where(s => s.TerminalId == terminalId)
            .Select(s => (DateTime?)s.OpenedAt)
            .MinAsync(ct);
        if (minShiftOpenedAt.HasValue)
            candidateDates.Add(POS.Shared.Services.BusinessDayClock.GetBusinessDate(minShiftOpenedAt.Value));

        var minOrderCreatedAt = await db.Orders
            .AsNoTracking()
            .Where(o => o.TerminalId == terminalId)
            .Select(o => (DateTime?)o.CreatedAt)
            .MinAsync(ct);
        if (minOrderCreatedAt.HasValue)
            candidateDates.Add(POS.Shared.Services.BusinessDayClock.GetBusinessDate(minOrderCreatedAt.Value));

        if (candidateTimestampUtc.HasValue)
            candidateDates.Add(POS.Shared.Services.BusinessDayClock.GetBusinessDate(candidateTimestampUtc.Value));

        var currentBizDate = POS.Shared.Services.BusinessDayClock.GetCurrentBusinessDate();
        DateOnly firstBusinessDate;
        if (candidateDates.Count > 0)
        {
            firstBusinessDate = candidateDates.Min();
        }
        else if (requestedBusinessDate.HasValue && requestedBusinessDate.Value <= currentBizDate)
        {
            firstBusinessDate = requestedBusinessDate.Value;
        }
        else
        {
            firstBusinessDate = currentBizDate;
        }

        string actor = string.IsNullOrWhiteSpace(configuredBy)
            ? $"AUTO_PROVISION:{terminal.TerminalCode}"
            : configuredBy.Trim();
        if (actor.Length > 100) actor = actor[..100];

        var state = new ZReadingTerminalState
        {
            TerminalId = terminalId,
            FirstBusinessDate = firstBusinessDate,
            OpeningAccumulatedSales = 0m,
            AccumulatedGrossSales = 0m,
            MutationVersion = 0,
            LastZNumber = 0,
            ResetCounter = null,
            LastBusinessDate = null,
            ConfiguredBy = actor,
            ConfiguredAt = POS.Shared.Services.BusinessDayClock.ManilaNow()
        };

        db.ZReadingTerminalStates.Add(state);
        try
        {
            await db.SaveChangesAsync(ct);
            return state;
        }
        catch (DbUpdateException)
        {
            db.Entry(state).State = EntityState.Detached;
            return await db.ZReadingTerminalStates
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.TerminalId == terminalId, ct);
        }
    }

    public async Task<ZReadingReadinessDto> ReadinessAsync(int terminalId, DateOnly date, CancellationToken ct = default)
    {
        var (startUtc, endUtc) = Period(date);
        var (start, end) = PeriodLocal(date);
        var result = new ZReadingReadinessDto { TerminalId = terminalId, BusinessDate = date, PeriodStartUtc = startUtc, PeriodEndUtc = endUtc, Enabled = Enabled };
        if (!Enabled) { result.Blockers.Add("Z-Reading is disabled."); return result; }
        if (db.Database.IsNpgsql())
        {
            var guardInstalled = await db.Database.SqlQueryRaw<bool>("SELECT to_regprocedure('public.pos_z_lock_terminal(integer)') IS NOT NULL AS \"Value\"").SingleAsync(ct);
            if (!guardInstalled) result.Blockers.Add("Required finalization-barrier SQL function public.pos_z_lock_terminal(integer) is not installed.");
        }
        var existing = await db.ZReadings.AsNoTracking().SingleOrDefaultAsync(x => x.TerminalId == terminalId && x.BusinessDate == date, ct);
        if (existing != null) { result.AlreadyGenerated = true; result.ExistingReportId = existing.Id; return result; }
        var terminal = await db.Terminals.AsNoTracking().SingleOrDefaultAsync(x => x.TerminalId == terminalId, ct);
        if (terminal == null || !terminal.IsActive) result.Blockers.Add("Terminal is missing or inactive.");
        var state = await db.ZReadingTerminalStates.AsNoTracking().SingleOrDefaultAsync(x => x.TerminalId == terminalId, ct);
        if (state == null) result.Blockers.Add("Verified first business date and opening accumulated gross sales have not been provisioned.");
        else
        {
            result.NextBusinessDate = state.LastBusinessDate?.AddDays(1) ?? state.FirstBusinessDate;
            if (date != result.NextBusinessDate) result.Blockers.Add($"Generate sequentially; next business date is {result.NextBusinessDate:yyyy-MM-dd}.");
            if (state.OpeningAccumulatedSales < 0 || state.AccumulatedGrossSales < state.OpeningAccumulatedSales) result.Blockers.Add("Invalid provisioned accumulated sales state.");
        }
        // A business day is finalized only after its 04:00 Asia/Manila cutoff, so no valid sale can ever land in a Z-finalized period
        // (the period-guard triggers reject events before the last Z period end) and the terminal never needs locking.
        if (endUtc > POS.Shared.Services.BusinessDayClock.UtcNow() && !configuration.GetValue<bool>("ZReading:BypassPeriodEndForTesting"))
            result.Blockers.Add($"Business day {date:yyyy-MM-dd} has not ended. Its Z-Reading can be generated from {end:yyyy-MM-dd hh:mm tt} (Asia/Manila).");
        var relevantShifts = await db.CashDrawerShifts.AsNoTracking()
            .Where(x => x.TerminalId == terminalId && x.OpenedAt < end)
            .ToListAsync(ct);

        var unresolvedOpenShift = relevantShifts.FirstOrDefault(x => x.Status == "OPEN");
        if (unresolvedOpenShift != null)
        {
            string openBizDate = POS.Shared.Services.BusinessDayClock.GetShiftBusinessDateString(unresolvedOpenShift.OpenedAt, unresolvedOpenShift.BusinessDate);
            if (string.Equals(unresolvedOpenShift.RecoveryStatus, TerminalClosingLockDto.RecoveryStatusUnverifiedCash, StringComparison.OrdinalIgnoreCase))
                result.Blockers.Add($"Unresolved cashier shift from Business Date {openBizDate} (cashier {unresolvedOpenShift.CashierId}) is flagged for unverified cash investigation and must be reconciled before Z-Reading.");
            else if (unresolvedOpenShift.OpenedAt < start)
                result.Blockers.Add($"Unresolved cashier shift from previous Business Date {openBizDate} (cashier {unresolvedOpenShift.CashierId}) requires supervisor overnight closing before Z-Reading.");
            else
                result.Blockers.Add("Open, incomplete, or cross-period shift requires reviewed closure/handoff.");
        }
        else if (relevantShifts.Any(x =>
            x.ClosedAt == null ||
            (x.ClosedAt > start && (x.OpenedAt < start || x.ClosedAt > end) &&
             !(string.Equals(x.ClosingType, TerminalClosingLockDto.ClosingTypeSupervisorOvernightRecovery, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(x.RecoveryStatus, TerminalClosingLockDto.RecoveryStatusResolved, StringComparison.OrdinalIgnoreCase) &&
               x.ActualCountedBalance.HasValue &&
               !string.IsNullOrWhiteSpace(x.ClosingDenominationsJson) &&
               !string.IsNullOrWhiteSpace(x.ClosedBySupervisorId) &&
               !string.IsNullOrWhiteSpace(x.RecoveryReason)))))
        {
            result.Blockers.Add("Open, incomplete, or cross-period shift requires reviewed closure/handoff.");
        }
        if (await db.CashDrawerShifts.AnyAsync(x => x.TerminalId == terminalId && x.Status == "CLOSED" &&
            x.OpenedAt >= start && x.OpenedAt < end &&
            (!x.ActualCountedBalance.HasValue ||
             (string.IsNullOrEmpty(x.ClosingDenominationsJson) && string.IsNullOrEmpty(x.ClosingOriginalDeclarationJson))), ct))
            result.Blockers.Add("Required cashier cash accountability (denomination count and declaration) is incomplete for one or more closed shifts.");
        if (await db.CashDrawerMovements.AnyAsync(x => x.TerminalId == terminalId && x.CreatedAt < end &&
            (x.Status == "PENDING_APPROVAL" || x.Status == "FAILED_CONFLICT" || x.Status == "NEEDS_ATTENTION"), ct))
            result.Blockers.Add("Cash movement approval or synchronization conflict is unresolved.");
        if (await db.HeldSales.AnyAsync(x => x.TerminalId == terminalId && x.CreatedAt < end && x.Status == "HELD", ct))
            result.Blockers.Add("Held sales must be resolved.");
        var orders = await db.Orders.AsNoTracking().Include(x => x.Payments).Where(x => x.TerminalId == terminalId && x.CreatedAt < end).ToListAsync(ct);
        if (orders.Any(x => x.OrderStatus != "CANCELLED" && x.OrderStatus != "VOIDED" &&
            (x.PaymentStatus != "PAID" && x.PaymentStatus != "REFUNDED" && x.PaymentStatus != "PARTIALLY_REFUNDED")))
            result.Blockers.Add("Unpaid or incomplete orders remain.");
        if (orders.Any(x => x.OrderStatus != "CANCELLED" && x.OrderStatus != "VOIDED" && x.OrderStatus != "COMPLETED" && x.OrderStatus != "RETURNED" && x.OrderStatus != "PARTIALLY_RETURNED"))
            result.Blockers.Add("Incomplete order lifecycle remains, regardless of paid flag.");
        if (orders.Any(x => x.InvoiceIssuedAt < end && x.InvoiceIssuedAt.HasValue &&
            (Math.Abs(x.Payments.Where(p => p.PaymentStatus == POS.Shared.Constants.PaymentStatuses.Paid || p.PaymentStatus == "REFUNDED").Sum(p => p.Amount) - x.TotalAmount) > .01m ||
             x.Payments.Any(p => (p.PaymentStatus == POS.Shared.Constants.PaymentStatuses.Paid || p.PaymentStatus == "REFUNDED") && BusinessDate(p.PaidAt) != BusinessDate(x.InvoiceIssuedAt.Value)))))
            result.Blockers.Add("Invoice totals/payment entries do not reconcile, or collections cross the invoice business date; review event attribution before finalization.");
        if (orders.Any(x => x.InvoiceIssuedAt < end && x.InvoiceIssuedAt.HasValue &&
            (x.Subtotal - x.DiscountAmount != x.TotalAmount)))
            result.Warnings.Add("Stored VAT removal/residual is reported separately as VatAdjustment; cashier net uses stored order totals.");
        if (orders.Any(x => x.Payments.Any(p => p.PaidAt < end && p.PaymentStatus != POS.Shared.Constants.PaymentStatuses.Paid && p.PaymentStatus != "REFUNDED" && p.PaymentStatus != "FAILED" && p.PaymentStatus != "CANCELLED")))
            result.Blockers.Add("Unresolved payment commits remain.");
        if (orders.Any(x => x.Payments.Any(p => p.PaymentStatus == POS.Shared.Constants.PaymentStatuses.Paid || p.PaymentStatus == "REFUNDED") &&
            (!x.InvoiceIssuedAt.HasValue || string.IsNullOrEmpty(x.InvoiceNumber))))
            result.Blockers.Add("Paid order has no authoritative invoice issuance timestamp/number; reconcile before finalization.");
        if (await db.SalesReturns.AnyAsync(x => x.TerminalId == terminalId && x.CreatedAt < end &&
            (x.Status != "COMPLETED" || x.CompletedAt == null), ct)) result.Blockers.Add("Unresolved return remains.");
        if (await db.Refunds.AnyAsync(x => x.OriginalPayment != null && x.OriginalPayment.Order.TerminalId == terminalId && x.RequestedAt < end && x.Status != "COMPLETED", ct))
            result.Blockers.Add("Unresolved refund remains.");
        result.Warnings.Add("API cannot inspect another device's outboxes. Drain all queues and explicitly confirm sole-device completeness on the authenticated current terminal.");
        result.IsReady = result.Blockers.Count == 0;
        return result;
    }

    public async Task<ZReadingReportDto?> GetAsync(int terminalId, DateOnly date, CancellationToken ct = default)
    {
        RequireEnabled();
        var row = await db.ZReadings.AsNoTracking().SingleOrDefaultAsync(x => x.TerminalId == terminalId && x.BusinessDate == date, ct);
        return row == null ? null : ReadSnapshot(row);
    }

    public async Task<ZReadingReportDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        RequireEnabled();
        var row = await db.ZReadings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        return row == null ? null : ReadSnapshot(row);
    }

    public async Task<ZReadingHistoryResponseDto> HistoryAsync(
        int? branchId,
        int? terminalId,
        DateOnly? fromDate,
        DateOnly? toDate,
        int page,
        int pageSize,
        CancellationToken ct = default)
    {
        RequireEnabled();
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.ZReadings.AsNoTracking().AsQueryable();

        if (branchId.HasValue) query = query.Where(x => x.BranchId == branchId.Value);
        if (terminalId.HasValue) query = query.Where(x => x.TerminalId == terminalId.Value);
        if (fromDate.HasValue) query = query.Where(x => x.BusinessDate >= fromDate.Value);
        if (toDate.HasValue) query = query.Where(x => x.BusinessDate <= toDate.Value);

        var total = await query.CountAsync(ct);

        var rows = await query
            .OrderByDescending(x => x.BusinessDate)
            .ThenByDescending(x => x.ZNumber)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var termIds = rows.Select(x => x.TerminalId).Distinct().ToList();
        var terminals = await db.Terminals.AsNoTracking()
            .Include(t => t.Outlet)
            .Include(t => t.Branch)
            .Where(t => termIds.Contains(t.TerminalId))
            .ToDictionaryAsync(t => t.TerminalId, ct);

        var items = new List<ZReadingHistoryItemDto>();
        foreach (var r in rows)
        {
            terminals.TryGetValue(r.TerminalId, out var term);
            var report = ReadSnapshot(r);
            items.Add(new ZReadingHistoryItemDto
            {
                Id = r.Id,
                TerminalId = r.TerminalId,
                TerminalCode = term?.TerminalCode ?? report.TerminalCode,
                TerminalName = term?.Name ?? report.TerminalName,
                BranchId = r.BranchId,
                BranchName = term?.Branch?.Name ?? report.BranchName,
                OutletId = r.OutletId,
                OutletName = term?.Outlet?.Name ?? report.OutletName,
                BusinessDate = r.BusinessDate,
                ZNumber = r.ZNumber,
                GeneratedAt = r.GeneratedAt,
                GeneratedBy = r.GeneratedBy,
                GrossSales = report.GrossSales,
                NetSales = report.NetSales,
                SaleCount = report.SaleCount,
                FirstInvoiceNumber = report.FirstInvoiceNumber,
                LastInvoiceNumber = report.LastInvoiceNumber,
                SnapshotSha256 = r.SnapshotSha256
            });
        }

        return new ZReadingHistoryResponseDto
        {
            TotalCount = total,
            Page = page,
            PageSize = pageSize,
            Items = items
        };
    }

    internal static ZReadingReportDto ReadSnapshot(ZReading row)
    {
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.SnapshotJson))) != row.SnapshotSha256)
            throw new ZReadingException(409, "Stored snapshot integrity check failed.");
        return JsonSerializer.Deserialize<ZReadingReportDto>(row.SnapshotJson) ?? throw new ZReadingException(409, "Stored snapshot cannot be read.");
    }

    public async Task<ZReadingReportDto> GenerateAsync(GenerateZReadingRequest request, string generatedBy, CancellationToken ct = default)
    {
        RequireEnabled();
        if (string.IsNullOrWhiteSpace(request.ClientOperationId) || request.ClientOperationId.Length > 100 || string.IsNullOrWhiteSpace(generatedBy))
            throw new ZReadingException(400, "Stable client operation ID and authenticated operator are required.");
        if (!request.AllLocalOutboxesDrained || !request.NoUnresolvedLocalTransactions || !request.SoleDeviceCompletenessConfirmed || string.IsNullOrWhiteSpace(request.DeviceIdentifier) || request.DeviceIdentifier.Length > 100)
            throw new ZReadingException(409, "All local outboxes, unresolved transactions and sole-device completeness must be explicitly confirmed.");
        await using var tx = await db.Database.BeginTransactionAsync(db.Database.IsNpgsql() ? System.Data.IsolationLevel.ReadCommitted : System.Data.IsolationLevel.Serializable, ct);
        await ShiftLifecycle.LockTerminalAsync(db, request.TerminalId, ct);
        var operation = await db.ZReadings.AsNoTracking().SingleOrDefaultAsync(x => x.ClientOperationId == request.ClientOperationId, ct);
        if (operation != null)
        {
            if (operation.TerminalId != request.TerminalId || operation.BusinessDate != request.BusinessDate || operation.DeviceIdentifier != request.DeviceIdentifier || operation.GeneratedBy != generatedBy)
                throw new ZReadingException(409, "Client operation ID belongs to a different request.");
            return ReadSnapshot(operation);
        }
        var existing = await db.ZReadings.AsNoTracking().SingleOrDefaultAsync(x => x.TerminalId == request.TerminalId && x.BusinessDate == request.BusinessDate, ct);
        if (existing != null) return ReadSnapshot(existing);
        var ready = await ReadinessAsync(request.TerminalId, request.BusinessDate, ct);
        if (!ready.IsReady) throw new ZReadingException(409, string.Join(" ", ready.Blockers));
        var state = await db.ZReadingTerminalStates.SingleAsync(x => x.TerminalId == request.TerminalId, ct);
        await db.Entry(state).ReloadAsync(ct);
        // Shared write fence invalidates a writer's stale SERIALIZABLE snapshot after it waited on the terminal.
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT public.pos_z_lock_terminal({request.TerminalId})", ct);
            await db.Entry(state).ReloadAsync(ct);
        }
        else
        {
            state.MutationVersion = checked(state.MutationVersion + 1);
            await db.SaveChangesAsync(ct);
        }
        var terminal = await db.Terminals.AsNoTracking().SingleAsync(x => x.TerminalId == request.TerminalId, ct);
        var report = new ZReadingReportDto
        {
            Id = Guid.NewGuid(), TerminalId = terminal.TerminalId, BranchId = terminal.BranchId, OutletId = terminal.OutletId,
            TerminalCode = terminal.TerminalCode, TerminalName = terminal.Name,
            BusinessDate = request.BusinessDate, PeriodStartUtc = ready.PeriodStartUtc, PeriodEndUtc = ready.PeriodEndUtc,
            GeneratedAt = POS.Shared.Services.BusinessDayClock.ManilaNow(), GeneratedBy = generatedBy, ClientOperationId = request.ClientOperationId,
            ZNumber = checked(state.LastZNumber + 1), ResetCounter = state.ResetCounter, PreviousAccumulatedSales = state.AccumulatedGrossSales
        };
        await AggregateAsync(report, ct);
        report.PresentAccumulatedSales = report.PreviousAccumulatedSales + report.GrossSales;
        var json = JsonSerializer.Serialize(report);
        db.ZReadings.Add(new ZReading
        {
            Id = report.Id, TerminalId = terminal.TerminalId, BranchId = terminal.BranchId, OutletId = terminal.OutletId,
            BusinessDate = report.BusinessDate, PeriodStartUtc = report.PeriodStartUtc, PeriodEndUtc = report.PeriodEndUtc,
            GeneratedAt = report.GeneratedAt, GeneratedBy = generatedBy, ClientOperationId = request.ClientOperationId,
            DeviceIdentifier = request.DeviceIdentifier, ZNumber = report.ZNumber!.Value, SnapshotJson = json,
            SnapshotSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))
        });
        state.LastZNumber = report.ZNumber.Value;
        state.LastBusinessDate = report.BusinessDate;
        state.AccumulatedGrossSales = report.PresentAccumulatedSales;

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return report;
    }

    /// <summary>Same aggregation as GenerateAsync for a terminal/date without saving anything or advancing any counter.</summary>
    public async Task<ZReadingReportDto> PreviewAsync(int terminalId, DateOnly date, CancellationToken ct = default)
    {
        RequireEnabled();
        var terminal = await db.Terminals.AsNoTracking().SingleAsync(x => x.TerminalId == terminalId, ct);
        var (startUtc, endUtc) = Period(date);
        var report = new ZReadingReportDto
        {
            TerminalId = terminal.TerminalId, BranchId = terminal.BranchId, OutletId = terminal.OutletId,
            TerminalCode = terminal.TerminalCode, TerminalName = terminal.Name,
            BusinessDate = date, PeriodStartUtc = startUtc, PeriodEndUtc = endUtc
        };
        await AggregateAsync(report, ct);
        return report;
    }

    // Manila is UTC+08 via TimeZoneInfo throughout supported fiscal dates; never use host Local timezone.
    public static DateOnly BusinessDate(DateTime value) => POS.Shared.Services.BusinessDayClock.GetBusinessDate(value);
    public static (DateTime StartUtc, DateTime EndUtc) Period(DateOnly date) => POS.Shared.Services.BusinessDayClock.GetPeriodUtc(date);
    public static (DateTime StartLocal, DateTime EndLocal) PeriodLocal(DateOnly date) => POS.Shared.Services.BusinessDayClock.GetPeriodLocal(date);
}
