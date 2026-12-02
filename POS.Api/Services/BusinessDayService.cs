using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using POS.Api.Models;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Api.Services;

public sealed class BusinessDayException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Outlet business days. The business date itself always comes from BusinessDayClock (04:00 Asia/Manila), so terminals never
/// depend on these rows: a missing, late or PENDING_CLOSE day can never block a sale. Rows are materialized idempotently on read.
/// </summary>
public sealed class BusinessDayService(PosDbContext db, IConfiguration configuration)
{
    public const string SystemActor = "SYSTEM";
    // Terminals report on change and at least every 5 minutes while online.
    public static readonly TimeSpan SyncReportStaleAfter = TimeSpan.FromMinutes(15);

    /// <summary>Rollover for every trading outlet, plus any (even deactivated) outlet whose OPEN day passed its cutoff. Optionally one organization/branch.</summary>
    public async Task EnsureCurrentAsync(int? organizationId = null, int? branchId = null, CancellationToken ct = default)
    {
        var current = BusinessDayClock.GetCurrentBusinessDate();
        var q = db.Outlets.AsNoTracking().Where(o =>
            (o.IsActive && db.Terminals.Any(t => t.OutletId == o.OutletId)) ||
            db.OutletBusinessDays.Any(d => d.OutletId == o.OutletId && d.Status == BusinessDayStatuses.Open && d.BusinessDate < current));
        if (organizationId.HasValue) q = q.Where(o => o.Branch.OrganizationId == organizationId.Value);
        if (branchId.HasValue) q = q.Where(o => o.BranchId == branchId.Value);
        foreach (var o in await q.OrderBy(o => o.OutletId).Select(o => new { o.OutletId, o.BranchId }).ToListAsync(ct))
            await EnsureOutletAsync(o.OutletId, o.BranchId, ct);
    }

    /// <summary>
    /// Idempotent and safe under concurrency/restarts: OPEN days past their cutoff become PENDING_CLOSE (never CLOSED), skipped dates are
    /// created as PENDING_CLOSE, and the current date is created OPEN. Conditional updates and ON CONFLICT DO NOTHING make each transition
    /// happen once; only the request that performed it writes the audit row.
    /// </summary>
    public async Task EnsureOutletAsync(int outletId, int branchId, CancellationToken ct = default)
    {
        var nowUtc = BusinessDayClock.UtcNow();
        var current = BusinessDayClock.GetBusinessDate(nowUtc);
        bool hasExpired = await db.OutletBusinessDays.AnyAsync(d => d.OutletId == outletId && d.Status == BusinessDayStatuses.Open && d.BusinessDate < current, ct);
        // Deactivated or terminal-less outlets only get their past OPEN day rolled over; no new days are created for them.
        bool trading = await db.Outlets.AnyAsync(o => o.OutletId == outletId && o.IsActive, ct) && await db.Terminals.AnyAsync(t => t.OutletId == outletId, ct);
        if (!hasExpired && (!trading || await db.OutletBusinessDays.AnyAsync(d => d.OutletId == outletId && d.BusinessDate >= current, ct)))
            return; // already current: no write transaction on read paths

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var expired = await db.OutletBusinessDays.AsNoTracking()
            .Where(d => d.OutletId == outletId && d.Status == BusinessDayStatuses.Open && d.BusinessDate < current)
            .OrderBy(d => d.BusinessDate)
            .Select(d => new { d.BusinessDayId, d.BusinessDate })
            .ToListAsync(ct);
        foreach (var d in expired)
        {
            var cutoffUtc = BusinessDayClock.GetPeriodUtc(d.BusinessDate).EndUtc;
            int changed = await db.OutletBusinessDays
                .Where(x => x.BusinessDayId == d.BusinessDayId && x.Status == BusinessDayStatuses.Open)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, BusinessDayStatuses.PendingClose)
                    .SetProperty(x => x.PendingCloseAtUtc, cutoffUtc), ct);
            if (changed == 1)
                AddAudit(d.BusinessDayId, outletId, d.BusinessDate, BusinessDayStatuses.PendingClose, SystemActor, "Automatic rollover at the 04:00 Asia/Manila cutoff.");
        }

        var latest = await db.OutletBusinessDays.Where(d => d.OutletId == outletId).MaxAsync(d => (DateOnly?)d.BusinessDate, ct);
        if (trading && latest.HasValue)
        {
            // No request reached the API across one or more cutoffs: create those days so none is skipped.
            for (var date = latest.Value.AddDays(1); date < current; date = date.AddDays(1))
            {
                if (await InsertIfMissingAsync(outletId, branchId, date, BusinessDayStatuses.PendingClose, nowUtc, ct) is long id)
                    AddAudit(id, outletId, date, BusinessDayStatuses.PendingClose, SystemActor, "Created after its 04:00 cutoff had already passed.");
            }
        }

        // A later OPEN day only exists if the server clock moved backwards; never open a second day then.
        bool laterDayOpen = await db.OutletBusinessDays.AnyAsync(d => d.OutletId == outletId && d.Status == BusinessDayStatuses.Open && d.BusinessDate > current, ct);
        if (trading && !laterDayOpen && await InsertIfMissingAsync(outletId, branchId, current, BusinessDayStatuses.Open, nowUtc, ct) is long openedId)
            AddAudit(openedId, outletId, current, "OPENED", SystemActor, null);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<long?> InsertIfMissingAsync(int outletId, int branchId, DateOnly date, string status, DateTime nowUtc, CancellationToken ct)
    {
        var (startUtc, endUtc) = BusinessDayClock.GetPeriodUtc(date);
        DateTime? pendingAtUtc = status == BusinessDayStatuses.PendingClose ? endUtc : null;
        int inserted = await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""OutletBusinessDays"" (""OutletId"", ""BranchId"", ""BusinessDate"", ""Status"", ""OpenedAtUtc"", ""PendingCloseAtUtc"", ""CreatedAtUtc"")
            VALUES ({outletId}, {branchId}, {date}, {status}, {startUtc}, {pendingAtUtc}, {nowUtc})
            ON CONFLICT DO NOTHING", ct); // no target: a racing insert may hit the date OR the one-OPEN-per-outlet index first
        if (inserted == 0) return null;
        return await db.OutletBusinessDays.Where(d => d.OutletId == outletId && d.BusinessDate == date).Select(d => d.BusinessDayId).SingleAsync(ct);
    }

    public async Task<List<BusinessDayDto>> ListAsync(int? organizationId, int? branchId, int? outletId, string? status, int recentDays = 14, CancellationToken ct = default)
    {
        if (status != null && status is not (BusinessDayStatuses.Open or BusinessDayStatuses.PendingClose or BusinessDayStatuses.Closed))
            throw new BusinessDayException(400, "Unknown business day status.");
        await EnsureCurrentAsync(organizationId, branchId, ct);
        var since = BusinessDayClock.GetCurrentBusinessDate().AddDays(-Math.Clamp(recentDays, 0, 366));
        var q = db.OutletBusinessDays.AsNoTracking().AsQueryable();
        if (organizationId.HasValue) q = q.Where(d => db.Branches.Any(b => b.BranchId == d.BranchId && b.OrganizationId == organizationId.Value));
        if (branchId.HasValue) q = q.Where(d => d.BranchId == branchId.Value);
        if (outletId.HasValue) q = q.Where(d => d.OutletId == outletId.Value);
        q = status == null
            ? q.Where(d => d.Status != BusinessDayStatuses.Closed || d.BusinessDate >= since)
            : q.Where(d => d.Status == status);
        var rows = await q.OrderByDescending(d => d.BusinessDate).ThenBy(d => d.OutletId).ToListAsync(ct);
        return await MapAsync(rows, ct);
    }

    public async Task<BusinessDayDashboardDto> DashboardAsync(long businessDayId, CancellationToken ct = default)
    {
        var day = await FindAsync(businessDayId, ct);
        if (day.Status == BusinessDayStatuses.Closed) return await ClosedSnapshotAsync(day, ct);
        await EnsureOutletAsync(day.OutletId, day.BranchId, ct);
        day = await FindAsync(businessDayId, ct);
        return day.Status == BusinessDayStatuses.Closed ? await ClosedSnapshotAsync(day, ct) : await BuildDashboardAsync(day, ct);
    }

    public async Task<CloseBusinessDayResultDto> CloseAsync(long businessDayId, string? exceptionReason, string closedBy, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(closedBy)) throw new BusinessDayException(400, "An authenticated user is required.");
        var reason = string.IsNullOrWhiteSpace(exceptionReason) ? null : exceptionReason.Trim();
        if (reason is { Length: > 1000 }) throw new BusinessDayException(400, "The exception reason must be 1000 characters or fewer.");

        var day = await FindAsync(businessDayId, ct);
        if (day.Status != BusinessDayStatuses.Closed) await EnsureOutletAsync(day.OutletId, day.BranchId, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serializes concurrent Close Day requests for this day; the loser then sees CLOSED and returns the same record.
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync($@"SELECT 1 FROM ""OutletBusinessDays"" WHERE ""BusinessDayId"" = {businessDayId} FOR UPDATE", ct);
        day = await FindAsync(businessDayId, ct);
        if (day.Status == BusinessDayStatuses.Closed)
        {
            await tx.CommitAsync(ct);
            return new CloseBusinessDayResultDto { Day = (await MapAsync([day], ct))[0], AlreadyClosed = true };
        }

        var dashboard = await BuildDashboardAsync(day, ct);
        if (dashboard.Blockers.Count > 0)
            throw new BusinessDayException(409, "Close Day is blocked: " + string.Join(" ", dashboard.Blockers));
        if (dashboard.Warnings.Count > 0 && (reason == null || reason.Length < 10))
            throw new BusinessDayException(409, "Record an exception reason (at least 10 characters) to accept: " + string.Join(" ", dashboard.Warnings));

        var nowUtc = BusinessDayClock.UtcNow();
        dashboard.Day.Status = BusinessDayStatuses.Closed;
        dashboard.Day.ClosedAtUtc = nowUtc;
        dashboard.Day.ClosedBy = closedBy;
        dashboard.Day.CloseExceptionReason = reason;
        dashboard.CanClose = false;
        var summaryJson = JsonSerializer.Serialize(dashboard);

        int changed = await db.OutletBusinessDays
            .Where(d => d.BusinessDayId == businessDayId && d.Status == BusinessDayStatuses.PendingClose)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, BusinessDayStatuses.Closed)
                .SetProperty(d => d.ClosedAtUtc, nowUtc)
                .SetProperty(d => d.ClosedBy, closedBy)
                .SetProperty(d => d.CloseExceptionReason, reason)
                .SetProperty(d => d.CloseSummaryJson, summaryJson), ct);
        if (changed != 1) throw new BusinessDayException(409, "The business day changed while closing. Reload and try again.");

        var cutoffUtc = day.PendingCloseAtUtc ?? BusinessDayClock.GetPeriodUtc(day.BusinessDate).EndUtc;
        var late = nowUtc - cutoffUtc;
        AddAudit(businessDayId, day.OutletId, day.BusinessDate, BusinessDayStatuses.Closed, closedBy,
            $"Closed {(int)late.TotalHours}h {late.Minutes}m after the 04:00 cutoff. Z-Readings: {dashboard.ZReadingsCompleted}. " +
            (dashboard.Warnings.Count > 0 ? "Accepted exceptions: " + string.Join(" ", dashboard.Warnings) : "No exceptions."));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new CloseBusinessDayResultDto { Day = (await MapAsync([await FindAsync(businessDayId, ct)], ct))[0] };
    }

    private async Task<OutletBusinessDay> FindAsync(long businessDayId, CancellationToken ct) =>
        await db.OutletBusinessDays.AsNoTracking().SingleOrDefaultAsync(d => d.BusinessDayId == businessDayId, ct)
        ?? throw new BusinessDayException(404, "Business day not found.");

    // A closed day shows exactly what was accepted at close time.
    private async Task<BusinessDayDashboardDto> ClosedSnapshotAsync(OutletBusinessDay day, CancellationToken ct)
    {
        var snapshot = day.CloseSummaryJson == null ? null : JsonSerializer.Deserialize<BusinessDayDashboardDto>(day.CloseSummaryJson);
        snapshot ??= new BusinessDayDashboardDto();
        snapshot.Day = (await MapAsync([day], ct))[0];
        snapshot.CanClose = false;
        return snapshot;
    }

    private async Task<BusinessDayDashboardDto> BuildDashboardAsync(OutletBusinessDay day, CancellationToken ct)
    {
        var date = day.BusinessDate;
        string dateText = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (startUtc, endUtc) = BusinessDayClock.GetPeriodUtc(date);
        var (_, endLocal) = BusinessDayClock.GetPeriodLocal(date);
        var nowUtc = BusinessDayClock.UtcNow();
        var z = new ZReadingService(db, configuration);
        var dash = new BusinessDayDashboardDto
        {
            Day = (await MapAsync([day], ct))[0],
            PeriodStartUtc = startUtc,
            PeriodEndUtc = endUtc,
            GeneratedAtUtc = nowUtc
        };

        if (day.Status == BusinessDayStatuses.Open)
            dash.Blockers.Add($"Business day {dateText} is still in progress. It can be closed after {endLocal:yyyy-MM-dd hh:mm tt} (Asia/Manila) once every terminal has its Z-Reading.");
        if (!z.Enabled)
            dash.Blockers.Add("Z-Reading is disabled (ZReading:Enabled=false); Close Day requires each terminal's Z-Reading.");

        var terminals = await db.Terminals.AsNoTracking().Where(t => t.OutletId == day.OutletId).OrderBy(t => t.TerminalCode).ToListAsync(ct);
        var ids = terminals.Select(t => t.TerminalId).ToList();
        var zRows = await db.ZReadings.AsNoTracking().Where(x => ids.Contains(x.TerminalId) && x.BusinessDate == date).ToDictionaryAsync(x => x.TerminalId, ct);
        var zStates = z.Enabled
            ? await db.ZReadingTerminalStates.AsNoTracking().Where(x => ids.Contains(x.TerminalId)).ToDictionaryAsync(x => x.TerminalId, ct)
            : new Dictionary<int, ZReadingTerminalState>();
        var openShifts = (await db.CashDrawerShifts.AsNoTracking().Where(s => ids.Contains(s.TerminalId) && s.Status == "OPEN").ToListAsync(ct))
            .Where(s => BusinessDayClock.GetShiftBusinessDate(s.OpenedAt, s.BusinessDate) <= date)
            .ToList();
        var sessions = await db.CashierSessions.AsNoTracking().Where(s => ids.Contains(s.TerminalId) && s.Status == "ACTIVE")
            .GroupBy(s => s.TerminalId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var syncs = await db.TerminalSyncStatuses.AsNoTracking().Where(s => ids.Contains(s.TerminalId)).ToDictionaryAsync(s => s.TerminalId, ct);
        var payments = new Dictionary<string, BusinessDayPaymentTotalDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var t in terminals)
        {
            var row = new BusinessDayTerminalStatusDto { TerminalId = t.TerminalId, TerminalCode = t.TerminalCode, TerminalName = t.Name, IsActive = t.IsActive };
            ZReadingReportDto? report = null;
            if (zRows.TryGetValue(t.TerminalId, out var zRow))
            {
                row.HasZReading = true;
                row.ZNumber = zRow.ZNumber;
                row.ZGeneratedAt = zRow.GeneratedAt;
                row.ZGeneratedBy = zRow.GeneratedBy;
                try { report = ZReadingService.ReadSnapshot(zRow); }
                catch (ZReadingException ex) { dash.Blockers.Add($"Terminal {t.TerminalCode}: saved Z-Reading #{zRow.ZNumber} failed verification ({ex.Message})."); }
            }
            else if (z.Enabled)
            {
                report = await z.PreviewAsync(t.TerminalId, date, ct);
                row.FiguresProvisional = true;
                if (day.Status == BusinessDayStatuses.PendingClose)
                    row.ZReadinessBlockers = (await z.ReadinessAsync(t.TerminalId, date, ct)).Blockers;
            }

            if (report != null)
            {
                row.HasActivity = report.SaleCount + report.ReturnCount + report.VoidCount > 0 || report.Payments.Count > 0 || report.Shifts.Count > 0;
                row.GrossSales = report.GrossSales;
                row.NetSales = report.NetSales;
                row.SaleCount = report.SaleCount;
                if (row.FiguresProvisional && row.HasActivity) dash.TotalsProvisional = true;
                Accumulate(dash, report, payments);
                foreach (var s in report.Shifts.Where(s => s.Discrepancy is { } d && d != 0m))
                {
                    dash.CashDiscrepancies.Add(new BusinessDayCashDiscrepancyDto
                    {
                        TerminalId = t.TerminalId, TerminalCode = t.TerminalCode, ShiftId = s.ShiftId, CashierId = s.CashierId,
                        ExpectedBalance = s.ExpectedBalance, ActualCountedBalance = s.ActualCountedBalance, Discrepancy = s.Discrepancy!.Value
                    });
                    dash.Warnings.Add($"Terminal {t.TerminalCode}, shift #{s.ShiftId} ({s.CashierId}): cash {(s.Discrepancy > 0 ? "over" : "short")} by {Math.Abs(s.Discrepancy!.Value):N2}.");
                }
            }

            // A Z-Reading is required from the terminal's first Z date on (the sequence never skips a date); a terminal that was never
            // provisioned needs one once it has any activity up to the end of this day.
            if (t.IsActive && z.Enabled)
            {
                row.ZReadingRequired = zStates.TryGetValue(t.TerminalId, out var state)
                    ? state.FirstBusinessDate <= date
                    : row.HasActivity || await HasActivityBeforeAsync(t.TerminalId, endLocal, ct);
            }

            row.OpenShiftCount = openShifts.Count(s => s.TerminalId == t.TerminalId);
            row.ActiveCashierSessions = sessions.GetValueOrDefault(t.TerminalId);

            if (syncs.TryGetValue(t.TerminalId, out var sync))
            {
                row.ReportedUnsyncedCount = sync.UnsyncedCount;
                row.ReportedFailedCount = sync.FailedCount;
                row.ReportedOldestUnsyncedAtUtc = sync.OldestUnsyncedAtUtc;
                row.SyncReportedAtUtc = sync.ReportedAtUtc;
                row.SyncReportStale = nowUtc - sync.ReportedAtUtc > SyncReportStaleAfter;
                dash.ReportedUnsyncedTotal += sync.UnsyncedCount;
                if (sync.UnsyncedCount > 0 && sync.OldestUnsyncedAtUtc < endUtc)
                {
                    dash.Warnings.Add(row.HasZReading
                        ? $"Terminal {t.TerminalCode} reports {sync.UnsyncedCount} unsynchronized record(s) older than the end of {dateText}, although its Z-Reading is finalized. Those records are not in the Z-Reading and the server will refuse them; investigate the terminal."
                        : $"Terminal {t.TerminalCode} reports {sync.UnsyncedCount} unsynchronized record(s) from {dateText} or earlier.");
                }
            }

            if (row.ZReadingRequired && !row.HasZReading)
            {
                dash.Blockers.Add($"Terminal {t.TerminalCode}: Z-Reading for {dateText} has not been generated." +
                    (row.ZReadinessBlockers.Count > 0 ? " " + string.Join(" ", row.ZReadinessBlockers) : ""));
            }
            else if (!row.HasZReading && row.HasActivity)
            {
                // Not blockable: no Z-Reading can ever be generated for this date (deactivated, or its Z sequence starts later).
                dash.Warnings.Add(!t.IsActive
                    ? $"Terminal {t.TerminalCode} is deactivated, had activity on {dateText} and has no Z-Reading; its figures are provisional. " +
                      (sync == null ? "It never reported its sync status." : $"Its last sync report was {BusinessDayClock.ToManilaTime(BusinessDayClock.NormalizeUtc(sync.ReportedAtUtc)):yyyy-MM-dd hh:mm tt}.")
                    : $"Terminal {t.TerminalCode} had activity on {dateText}, before its Z-Reading sequence starts ({zStates.GetValueOrDefault(t.TerminalId)?.FirstBusinessDate:yyyy-MM-dd}); these figures are provisional and not covered by any Z-Reading.");
            }

            dash.Terminals.Add(row);
        }

        foreach (var s in openShifts)
        {
            var code = terminals.First(t => t.TerminalId == s.TerminalId).TerminalCode;
            dash.OpenShifts.Add(new BusinessDayOpenShiftDto { TerminalId = s.TerminalId, TerminalCode = code, ShiftId = s.ShiftId, CashierId = s.CashierId, OpenedAt = s.OpenedAt });
            dash.Blockers.Add($"Terminal {code}: shift #{s.ShiftId} ({s.CashierId}) from {BusinessDayClock.GetShiftBusinessDateString(s.OpenedAt, s.BusinessDate)} is still open. Close it, or use supervisor overnight recovery.");
        }

        dash.Payments = payments.Values.OrderBy(p => p.PaymentMethod, StringComparer.OrdinalIgnoreCase).ToList();
        dash.Refunds = dash.Payments.Sum(p => p.Refunds);
        dash.TerminalCount = terminals.Count;
        dash.ActiveTerminalCount = terminals.Count(t => t.IsActive);
        dash.ZReadingsCompleted = dash.Terminals.Count(r => r.HasZReading);
        dash.ZReadingsMissing = dash.Terminals.Count(r => r.ZReadingRequired && !r.HasZReading);
        dash.OpenShiftCount = dash.OpenShifts.Count;
        dash.ActiveCashierSessionCount = dash.Terminals.Sum(r => r.ActiveCashierSessions);
        dash.CanClose = day.Status == BusinessDayStatuses.PendingClose && dash.Blockers.Count == 0;
        dash.RequiresExceptionReason = dash.Warnings.Count > 0;
        return dash;
    }

    private async Task<bool> HasActivityBeforeAsync(int terminalId, DateTime endLocal, CancellationToken ct) =>
        await db.Orders.AnyAsync(o => o.TerminalId == terminalId && o.CreatedAt < endLocal, ct) ||
        await db.CashDrawerShifts.AnyAsync(s => s.TerminalId == terminalId && s.OpenedAt < endLocal, ct);

    private static void Accumulate(BusinessDayDashboardDto dash, ZReadingReportDto report, Dictionary<string, BusinessDayPaymentTotalDto> payments)
    {
        dash.GrossSales += report.GrossSales;
        dash.Discounts += report.Discounts;
        dash.Returns += report.Returns;
        dash.Voids += report.Voids;
        dash.NetSales += report.NetSales;
        dash.SaleCount += report.SaleCount;
        dash.ReturnCount += report.ReturnCount;
        dash.VoidCount += report.VoidCount;
        foreach (var p in report.Payments)
        {
            if (!payments.TryGetValue(p.PaymentMethod, out var total))
                payments[p.PaymentMethod] = total = new BusinessDayPaymentTotalDto { PaymentMethod = p.PaymentMethod };
            total.PaymentCount += p.PaymentCount;
            total.Collections += p.Collections;
            total.Refunds += p.Refunds;
            total.NetCollections += p.NetCollections;
        }
    }

    private async Task<List<BusinessDayDto>> MapAsync(IReadOnlyCollection<OutletBusinessDay> rows, CancellationToken ct)
    {
        var outletIds = rows.Select(r => r.OutletId).Distinct().ToList();
        var outlets = await db.Outlets.AsNoTracking().Include(o => o.Branch).Where(o => outletIds.Contains(o.OutletId)).ToDictionaryAsync(o => o.OutletId, ct);
        return rows.Select(r =>
        {
            outlets.TryGetValue(r.OutletId, out var outlet);
            return new BusinessDayDto
            {
                BusinessDayId = r.BusinessDayId, OutletId = r.OutletId, OutletName = outlet?.Name ?? "", BranchId = r.BranchId,
                BranchName = outlet?.Branch?.Name ?? "", BusinessDate = r.BusinessDate, Status = r.Status, OpenedAtUtc = r.OpenedAtUtc,
                PendingCloseAtUtc = r.PendingCloseAtUtc, ClosedAtUtc = r.ClosedAtUtc, ClosedBy = r.ClosedBy, CloseExceptionReason = r.CloseExceptionReason
            };
        }).ToList();
    }

    private void AddAudit(long businessDayId, int outletId, DateOnly date, string action, string performedBy, string? detail) =>
        db.OutletBusinessDayAuditLogs.Add(new OutletBusinessDayAuditLog
        {
            BusinessDayId = businessDayId, OutletId = outletId, BusinessDate = date, Action = action, PerformedBy = performedBy,
            Detail = detail is { Length: > 2000 } ? detail[..2000] : detail, CreatedAtUtc = BusinessDayClock.UtcNow()
        });
}
