using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using POS.Api.Controllers;
using POS.Api.Models;
using POS.Api.Services;
using POS.Client.Data;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Tests;

/// <summary>Outlet business day / Close Day scenarios (SQLite). PostgreSQL concurrency lives in BusinessDayPgConcurrencyTests.</summary>
public static partial class Program
{
    private static async Task RunBusinessDayTestsAsync()
    {
        await RunTestAsync("BD-01 Close Day: 3 terminals Z-Read and stay usable, forgotten close -> PENDING_CLOSE, new day trades, late close, auth, outlet independence, immutability", TestBusinessDay01_MultiTerminalLateCloseAuthAndOutletIndependence);
        await RunTestAsync("BD-02 Rollover: gap days created PENDING_CLOSE (never CLOSED), idempotent ensure, single OPEN per outlet, crash mid-rollover recovers", TestBusinessDay02_GapFillIdempotencyAndRestart);
        await RunTestAsync("BD-03 Offline sale recorded before 04:00 syncs after rollover into its original business day; sync-status warning; Z + close", TestBusinessDay03_OfflineSyncAcrossRollover);
        await RunTestAsync("BD-04 Terminal sync-status endpoint: own terminal only, validated, upserted, stale after 15 min", TestBusinessDay04_TerminalSyncStatusEndpoint);
        await RunTestAsync("BD-06 Deactivated outlet only rolls over (no new days); activity outside any Z sequence needs an accepted exception; Manila times in warnings", TestBusinessDay06_InactiveOutletAndUncoveredActivity);
        await RunTestAsync("BD-05 Terminal outbox summary: Manila vs UTC stamped rows, failed = outside the retry pipeline", TestBusinessDay05_OutboxSummary);
        await RunBusinessDayPgConcurrencyTestAsync();
    }

    private static readonly DateOnly BdDate = new(2026, 11, 20);

    // Manila wall-clock -> UTC for the test clock.
    private static DateTime BdUtc(DateOnly date, int hour, int minute = 0) =>
        BusinessDayClock.ManilaToUtc(date.ToDateTime(new TimeOnly(hour, minute)));

    private static void BdSetClock(DateTime utc) => BusinessDayClock.UtcNowProvider = () => utc;

    private static IConfiguration BdConfig() => BuildWorkflowJwtConfig();

    private static async Task<(SqliteConnection Conn, TestPosDbContext Db)> CreateBusinessDayEnvAsync()
    {
        var (conn, db, shift) = await CreateTestEnvAsync();
        db.CashDrawerShifts.Remove(shift);
        (await db.Branches.SingleAsync(b => b.BranchId == 1)).TaxType = "Non-VAT";
        db.Branches.Add(new Branch { BranchId = 2, OrganizationId = 1, Name = "North Branch", TaxType = "Non-VAT", IsActive = true });
        db.Outlets.AddRange(
            new Outlet { OutletId = 2, BranchId = 1, OutletCode = "ANNEX", Name = "Annex", IsActive = true },
            new Outlet { OutletId = 3, BranchId = 2, OutletCode = "NORTH", Name = "North", IsActive = true });
        db.Terminals.AddRange(
            new Terminal { TerminalId = 2, BranchId = 1, OutletId = 1, TerminalCode = "POS-2", Name = "Counter 2", IsActive = true },
            new Terminal { TerminalId = 3, BranchId = 1, OutletId = 1, TerminalCode = "POS-3", Name = "Counter 3", IsActive = true },
            new Terminal { TerminalId = 4, BranchId = 1, OutletId = 2, TerminalCode = "ANX-1", Name = "Annex 1", IsActive = true },
            new Terminal { TerminalId = 5, BranchId = 2, OutletId = 3, TerminalCode = "NTH-1", Name = "North 1", IsActive = true });
        db.Users.Add(new User { UserId = 4, Username = "senior1", Role = "Senior Cashier", PinCode = "4444", PasswordHash = "x" });
        foreach (var t in new[] { 1, 2, 3, 4 })
        {
            db.InvoiceSequences.Add(new InvoiceSequence
            {
                TerminalId = t, SeriesCode = $"BD{t}-2026", Prefix = $"BD{t}", StartingNumber = 1, EndingNumber = 100000,
                LastIssuedNumber = 0, PaddingLength = 6, IsActive = true
            });
        }
        await db.SaveChangesAsync();
        return (conn, db);
    }

    private static TestPosDbContext BdNewContext(SqliteConnection conn) =>
        new(new DbContextOptionsBuilder<PosDbContext>().UseSqlite(conn).Options);

    // Mirrors the JWT from AuthController.Login: client scope + organization_id; branch_id/terminal_id only on terminal logins.
    private static BusinessDaysController BdController(PosDbContext db, string username, string role, int? branchId = null, int? terminalId = null, int organizationId = 1)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, username),
            new(ClaimTypes.NameIdentifier, "1"),
            new(ClaimTypes.Role, role),
            new(PosPermissions.IdentityScopeClaimType, PosPermissions.ClientScope),
            new(PosPermissions.OrganizationIdClaimType, organizationId.ToString())
        };
        if (branchId.HasValue) claims.Add(new Claim("branch_id", branchId.Value.ToString()));
        if (terminalId.HasValue) claims.Add(new Claim("terminal_id", terminalId.Value.ToString()));
        return new BusinessDaysController(db, BdConfig())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) } }
        };
    }

    private static async Task<CashDrawerShiftDto> BdOpenShiftAsync(PosDbContext db, int terminalId, string cashier, string clientShiftId)
    {
        var cd = CreateTerminalScopedCashDrawerController(db, cashier, "Cashier", terminalId);
        var res = await cd.OpenShift(new OpenShiftDto { BranchId = 1, TerminalId = terminalId, CashierId = cashier, ClientShiftId = clientShiftId, OpeningFloat = 1000m });
        Assert(res is OkObjectResult, $"OpenShift {clientShiftId} on T{terminalId} must succeed, got {res.GetType().Name}: {(res as ObjectResult)?.Value}.");
        return (CashDrawerShiftDto)((OkObjectResult)res).Value!;
    }

    private static async Task<IActionResult> BdCloseShiftAsync(PosDbContext db, CashDrawerShiftDto shift, int terminalId, string cashier, decimal counted, DateTime? closedAtManila = null)
    {
        var cd = CreateTerminalScopedCashDrawerController(db, cashier, "Cashier", terminalId);
        return await cd.CloseShift(new CloseShiftDto
        {
            ShiftId = shift.ShiftId,
            ClientCloseId = $"close-{shift.ClientShiftId}",
            ClosedAt = closedAtManila,
            IsDeclarationConfirmed = true,
            Denominations = new List<CashDenominationLineDto> { new() { Type = "BILL", Denomination = 100m, Quantity = (int)(counted / 100m) } }
        });
    }

    private static async Task BdSyncSaleAsync(PosDbContext db, CashDrawerShiftDto shift, int terminalId, string cashier, int number, decimal amount, DateTime manilaAt)
    {
        var sync = CreateTerminalSyncController(db, terminalId);
        SetUserContext(sync, cashier, "Cashier", 1, terminalId);
        var res = await sync.SyncTransaction(new OfflineTransactionSyncRequest
        {
            LocalTransactionId = $"bd-t{terminalId}-{number}",
            OrderNumber = $"BDT{terminalId}-{number:D6}",
            InvoiceNumber = $"BD{terminalId}{number:D6}",
            BranchId = 1,
            TerminalId = terminalId,
            CashierId = cashier,
            ShiftId = shift.ShiftId,
            ClientShiftId = shift.ClientShiftId,
            OrderType = "DINING",
            TransactionDate = manilaAt,
            DeviceTimeZoneId = "Asia/Manila",
            DeviceUtcOffsetMinutes = 480,
            Subtotal = amount,
            DiscountAmount = 0m,
            TotalAmount = amount,
            VatableSales = 0m,
            VatExemptSales = amount,
            ZeroRatedSales = 0m,
            VatAmount = 0m,
            PayloadHash = $"hash-bd-t{terminalId}-{number}",
            Items = new List<OfflineTransactionItemDto> { new() { ProductId = 1, ProductName = "Rice Meal", Quantity = 1m, UnitPrice = amount, LineTotal = amount } },
            Payments = new List<OfflinePaymentDto>
            {
                new() { PaymentMethod = "CASH", Amount = amount, TenderedAmount = amount, ChangeAmount = 0m, PaymentStatus = "PAID", PaidAt = manilaAt }
            }
        });
        Assert(res.Result is OkObjectResult, $"Sale {number} on T{terminalId} at {manilaAt:yyyy-MM-dd HH:mm} must sync, got {res.Result?.GetType().Name}: {(res.Result as ObjectResult)?.Value}.");
    }

    private static async Task<ZReadingReportDto> BdGenerateZAsync(PosDbContext db, int terminalId, DateOnly date) =>
        await new ZReadingService(db, BdConfig()).GenerateAsync(new GenerateZReadingRequest
        {
            TerminalId = terminalId,
            BusinessDate = date,
            ClientOperationId = $"bd-z-t{terminalId}-{date:yyyyMMdd}",
            DeviceIdentifier = $"TEST-DEV-{terminalId:D2}",
            AllLocalOutboxesDrained = true,
            NoUnresolvedLocalTransactions = true,
            SoleDeviceCompletenessConfirmed = true
        }, "senior1");

    private static async Task<OutletBusinessDay> BdDayAsync(PosDbContext db, int outletId, DateOnly date) =>
        await db.OutletBusinessDays.AsNoTracking().SingleAsync(d => d.OutletId == outletId && d.BusinessDate == date);

    private static async Task<BusinessDayDashboardDto> BdDashboardAsync(PosDbContext db, long id)
    {
        var res = await BdController(db, "manager1", "Manager", branchId: 1).Dashboard(id);
        Assert(res is OkObjectResult, $"Dashboard {id} must load, got {res.GetType().Name}: {(res as ObjectResult)?.Value}.");
        return (BusinessDayDashboardDto)((OkObjectResult)res).Value!;
    }

    private static bool BdIsForbidden(IActionResult r) => r is ForbidResult || (r as ObjectResult)?.StatusCode == 403;

    // Scenarios 1-5, 7-10, 14, 15.
    private static async Task TestBusinessDay01_MultiTerminalLateCloseAuthAndOutletIndependence()
    {
        try
        {
            BdSetClock(BdUtc(BdDate, 14));
            var (conn, db) = await CreateBusinessDayEnvAsync();
            await using var _c = conn;
            var cfg = BdConfig();
            var next = BdDate.AddDays(1);

            await new BusinessDayService(db, cfg).EnsureCurrentAsync();
            Assert(await db.OutletBusinessDays.CountAsync() == 3 && await db.OutletBusinessDays.AllAsync(d => d.Status == BusinessDayStatuses.Open && d.BusinessDate == BdDate),
                "Each active outlet with terminals must get exactly one OPEN day for the current business date.");

            // Scenario 1: three terminals under one outlet trade on day D; the Annex outlet trades on T4.
            var s1 = await BdOpenShiftAsync(db, 1, "cashier1", "bd01-t1-d");
            await BdSyncSaleAsync(db, s1, 1, "cashier1", 1, 500m, BdDate.ToDateTime(new TimeOnly(14, 5)));
            Assert(await BdCloseShiftAsync(db, s1, 1, "cashier1", 1500m) is OkObjectResult, "T1 Close Cashier must succeed.");
            var s2 = await BdOpenShiftAsync(db, 2, "cashier2", "bd01-t2-d");
            await BdSyncSaleAsync(db, s2, 2, "cashier2", 1, 300m, BdDate.ToDateTime(new TimeOnly(14, 10)));
            Assert(await BdCloseShiftAsync(db, s2, 2, "cashier2", 1200m) is OkObjectResult, "T2 Close Cashier (short by 100) must succeed.");
            var s3 = await BdOpenShiftAsync(db, 3, "cashier1", "bd01-t3-d");
            await BdSyncSaleAsync(db, s3, 3, "cashier1", 1, 200m, BdDate.ToDateTime(new TimeOnly(14, 12)));
            Assert(await BdCloseShiftAsync(db, s3, 3, "cashier1", 1200m) is OkObjectResult, "T3 Close Cashier must succeed.");
            var s4 = await BdOpenShiftAsync(db, 4, "cashier1", "bd01-t4-d");
            await BdSyncSaleAsync(db, s4, 4, "cashier1", 1, 200m, BdDate.ToDateTime(new TimeOnly(14, 15)));
            Assert(await BdCloseShiftAsync(db, s4, 4, "cashier1", 1200m) is OkObjectResult, "T4 Close Cashier must succeed.");

            var dayD = await BdDayAsync(db, 1, BdDate);
            var earlyClose = await BdController(db, "manager1", "Manager", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest()) as ObjectResult;
            Assert(earlyClose?.StatusCode == 409 && earlyClose.Value?.ToString()?.Contains("still in progress") == true,
                $"An OPEN (in-progress) day must not be closable, got {earlyClose?.StatusCode}: {earlyClose?.Value}.");

            // Scenarios 5-7: nobody closes the day; at 05:00 the next morning it is PENDING_CLOSE and the new day is OPEN.
            var rolloverUtc = BdUtc(next, 5);
            BdSetClock(rolloverUtc);
            var listRes = await BdController(db, "manager1", "Manager", branchId: 1).List(null, null) as OkObjectResult;
            var list = (List<BusinessDayDto>)listRes!.Value!;
            Assert(list.All(d => d.BranchId == 1) && list.Count(d => d.OutletId == 1) == 2 && list.Count(d => d.OutletId == 2) == 2,
                "A branch Manager must list only their branch's outlets (D and D+1 for each).");
            dayD = await BdDayAsync(db, 1, BdDate);
            Assert(dayD.Status == BusinessDayStatuses.PendingClose && dayD.ClosedAtUtc == null && dayD.PendingCloseAtUtc == BusinessDayClock.GetPeriodUtc(BdDate).EndUtc,
                "A forgotten day must roll to PENDING_CLOSE at its 04:00 cutoff and never be auto-closed.");
            Assert((await BdDayAsync(db, 1, next)).Status == BusinessDayStatuses.Open, "The new business day must be OPEN.");

            // Scenario 8: terminals keep trading on the new day while D is pending.
            var s1Next = await BdOpenShiftAsync(db, 1, "cashier2", "bd01-t1-d1");
            await BdSyncSaleAsync(db, s1Next, 1, "cashier2", 2, 100m, next.ToDateTime(new TimeOnly(5, 5)));
            var s3Next = await BdOpenShiftAsync(db, 3, "cashier1", "bd01-t3-d1");
            await BdSyncSaleAsync(db, s3Next, 3, "cashier1", 2, 100m, next.ToDateTime(new TimeOnly(5, 10)));

            var dash = await BdDashboardAsync(db, dayD.BusinessDayId);
            Assert(dash.SaleCount == 3 && dash.NetSales == 1000m && dash.TotalsProvisional,
                $"Day D must show only its own sales (3 / 1000, provisional), got {dash.SaleCount} / {dash.NetSales} provisional={dash.TotalsProvisional}.");
            Assert(dash.Blockers.Count(b => b.Contains("Z-Reading for 2026-11-20 has not been generated")) == 3 && dash.ZReadingsMissing == 3 && !dash.CanClose,
                $"Every terminal must block Close Day until its Z-Reading exists; blockers: {string.Join(" | ", dash.Blockers)}");
            Assert(dash.OpenShiftCount == 0, "Shifts opened on the new business day must not block closing the previous day.");
            var blockedClose = await BdController(db, "manager1", "Manager", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "Trying to force the close anyway" }) as ObjectResult;
            Assert(blockedClose?.StatusCode == 409, "Blockers can never be overridden with an exception reason.");

            // Scenario 2: every terminal completes its Z-Reading for D (after the cutoff).
            foreach (var t in new[] { 1, 2, 3 })
            {
                var z = await BdGenerateZAsync(db, t, BdDate);
                Assert(z.ZNumber == 1, $"T{t} Z-Reading for D must be Z#1.");
            }

            // Scenarios 3-4: no terminal is locked; other cashiers can log in and start sessions.
            Assert(await db.Terminals.AllAsync(t => t.ClosedBusinessDate == null), "Z-Reading must never lock a terminal.");
            var auth = new AuthController(db, cfg);
            Assert(await auth.PinLogin(new PinLoginDto { PinCode = "4444", TerminalId = 1, BranchId = 1 }) is OkObjectResult, "T1 must accept a login after its Z-Reading.");
            Assert(await auth.PinLogin(new PinLoginDto { PinCode = "1111", TerminalId = 2, BranchId = 1 }) is OkObjectResult, "T2 must accept another cashier after its Z-Reading.");
            await BdOpenShiftAsync(db, 2, "cashier1", "bd01-t2-d1");

            dash = await BdDashboardAsync(db, dayD.BusinessDayId);
            Assert(dash.ZReadingsCompleted == 3 && dash.ZReadingsMissing == 0 && dash.Blockers.Count == 0 && dash.CanClose && !dash.TotalsProvisional,
                $"With all Z-Readings done Day D must be closable; blockers: {string.Join(" | ", dash.Blockers)}");
            Assert(dash.NetSales == 1000m && dash.SaleCount == 3 && dash.Payments.Single().Collections == 1000m,
                "Close Day totals must equal the sum of the terminals' Z-Readings.");
            Assert(dash.CashDiscrepancies.Count == 1 && dash.CashDiscrepancies[0].Discrepancy == -100m && dash.RequiresExceptionReason,
                "The T2 cash shortage must be a warning that requires an exception reason.");

            // Scenario 14: unauthorized users cannot close.
            Assert(BdIsForbidden(await BdController(db, "cashier1", "Cashier", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "cashier attempt to close" })), "A Cashier must be refused.");
            Assert(BdIsForbidden(await BdController(db, "senior1", "Senior Cashier", branchId: 1, terminalId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "senior attempt to close" })), "A Senior Cashier must be refused.");
            Assert(BdIsForbidden(await BdController(db, "POS-1", "Terminal", branchId: 1, terminalId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "terminal attempt to close" })), "A terminal token must be refused.");
            Assert(BdIsForbidden(await BdController(db, "manager2", "Manager", branchId: 2).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "other branch manager" })), "A Manager of another branch must be refused.");
            Assert(BdIsForbidden(await BdController(db, "admin9", "Admin", organizationId: 2).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "other organization admin" })), "An Admin of another organization must be refused.");
            Assert(BdIsForbidden(await BdController(db, "admin9", "Admin", organizationId: 2).Dashboard(dayD.BusinessDayId)), "Another organization must not read the dashboard.");
            var otherOrgList = (List<BusinessDayDto>)((OkObjectResult)await BdController(db, "admin9", "Admin", organizationId: 2).List(null, null)).Value!;
            Assert(otherOrgList.Count == 0, "Another organization must not list this organization's business days.");
            Assert(BdIsForbidden(await BdController(db, "platform", PosPermissions.AgresSystemAdminRole).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "platform admin attempt" })), "The AGRES platform admin must be refused.");
            // A POS.Web Manager login has no branch_id: organization-wide, like the other POS.Web screens.
            Assert(await BdController(db, "manager1", "Manager").Dashboard(dayD.BusinessDayId) is OkObjectResult, "A POS.Web Manager (no branch claim) must reach the Close Day dashboard.");
            Assert((await BdDayAsync(db, 1, BdDate)).Status == BusinessDayStatuses.PendingClose, "Refused attempts must not change the day.");

            // Scenario 10: the manager closes late (next day 10:00), recording the actual time, user and accepted exception.
            var ordersBefore = await db.Orders.AsNoTracking().OrderBy(o => o.OrderId).Select(o => new { o.OrderId, o.CreatedAt, o.TotalAmount }).ToListAsync();
            var lateUtc = BdUtc(BdDate.AddDays(2), 10);
            BdSetClock(lateUtc);
            var noReason = await BdController(db, "manager1", "Manager", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest()) as ObjectResult;
            Assert(noReason?.StatusCode == 409 && noReason.Value?.ToString()?.Contains("exception reason") == true, "Warnings must require an exception reason.");
            var closeRes = await BdController(db, "manager1", "Manager", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "T2 short 100, cashier2 written up" }) as OkObjectResult;
            Assert(closeRes != null, "Late Close Day must succeed.");
            var closed = (CloseBusinessDayResultDto)closeRes!.Value!;
            Assert(!closed.AlreadyClosed && closed.Day.Status == BusinessDayStatuses.Closed && closed.Day.ClosedBy == "manager1" && closed.Day.ClosedAtUtc == lateUtc
                   && closed.Day.CloseExceptionReason == "T2 short 100, cashier2 written up",
                "Close Day must record CLOSED, the actual close time, the user and the exception reason.");
            var closedAudits = await db.OutletBusinessDayAuditLogs.AsNoTracking().Where(a => a.BusinessDayId == dayD.BusinessDayId && a.Action == BusinessDayStatuses.Closed).ToListAsync();
            Assert(closedAudits.Count == 1 && closedAudits[0].PerformedBy == "manager1" && closedAudits[0].Detail!.Contains("30h 0m after the 04:00 cutoff"),
                $"Close Day must write one audit row with its lateness, got: {string.Join(" | ", closedAudits.Select(a => a.Detail))}");

            // Scenario 8: idempotent repeat.
            var again = (CloseBusinessDayResultDto)((OkObjectResult)await BdController(db, "manager1", "Manager", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest())).Value!;
            Assert(again.AlreadyClosed && again.Day.ClosedAtUtc == lateUtc, "A repeated Close Day must return the existing close.");
            Assert(await db.OutletBusinessDayAuditLogs.CountAsync(a => a.BusinessDayId == dayD.BusinessDayId && a.Action == BusinessDayStatuses.Closed) == 1, "A repeated Close Day must not audit twice.");

            // Scenario 9: transactions keep their timestamps (and so their business dates).
            var ordersAfter = await db.Orders.AsNoTracking().OrderBy(o => o.OrderId).Select(o => new { o.OrderId, o.CreatedAt, o.TotalAmount }).ToListAsync();
            Assert(ordersBefore.SequenceEqual(ordersAfter), "Close Day must never modify transactions.");
            var datesByTerminal = (await db.Orders.AsNoTracking().Select(o => new { o.TerminalId, o.CreatedAt }).ToListAsync())
                .Select(o => (o.TerminalId, Date: BusinessDayClock.GetShiftBusinessDate(o.CreatedAt))).ToList();
            Assert(datesByTerminal.Count(x => x.Date == BdDate) == 4 && datesByTerminal.Count(x => x.Date == next) == 2,
                "Sales must keep their original business dates (4 on D incl. Annex, 2 on D+1).");

            var snapshot = await BdDashboardAsync(db, dayD.BusinessDayId);
            Assert(snapshot.Day.Status == BusinessDayStatuses.Closed && snapshot.NetSales == 1000m && !snapshot.CanClose, "A closed day must show its stored close snapshot.");

            // Scenario 15: the Annex outlet is untouched and blocked only by its own terminal; the North outlet closes independently.
            var annexD = await BdDayAsync(db, 2, BdDate);
            Assert(annexD.Status == BusinessDayStatuses.PendingClose, "Closing one outlet must not close another.");
            var annexDash = await BdDashboardAsync(db, annexD.BusinessDayId);
            Assert(annexDash.Blockers.Any(b => b.Contains("ANX-1")) && annexDash.Terminals.Single().TerminalCode == "ANX-1" && annexDash.NetSales == 200m,
                "An outlet's dashboard must cover only its own terminals.");
            var northD = await BdDayAsync(db, 3, BdDate);
            var northClose = await BdController(db, "admin1", "Admin").Close(northD.BusinessDayId, new CloseBusinessDayRequest()) as OkObjectResult;
            Assert(northClose != null && ((CloseBusinessDayResultDto)northClose.Value!).Day.Status == BusinessDayStatuses.Closed, "An Admin can close an idle outlet in another branch.");
            Assert((await BdDayAsync(db, 2, BdDate)).Status == BusinessDayStatuses.PendingClose, "The Annex day must still be pending.");
            Assert(await db.OutletBusinessDays.GroupBy(d => d.OutletId).AllAsync(g => g.Count(d => d.Status == BusinessDayStatuses.Open) == 1),
                "Each outlet must have exactly one OPEN day.");

            // Closed days and audit rows are immutable.
            var tracked = await db.OutletBusinessDays.SingleAsync(d => d.BusinessDayId == dayD.BusinessDayId);
            tracked.CloseExceptionReason = "rewritten";
            bool rejected = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, "A CLOSED business day must be immutable.");
            db.ChangeTracker.Clear();
            db.OutletBusinessDayAuditLogs.Remove(await db.OutletBusinessDayAuditLogs.FirstAsync());
            rejected = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, "Business-day audit rows must be append-only.");
            db.ChangeTracker.Clear();
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    // Scenarios 6, 7 and 12 (restart during rollover); simultaneous initialization is proven on PostgreSQL in BD-PG.
    private static async Task TestBusinessDay02_GapFillIdempotencyAndRestart()
    {
        try
        {
            BdSetClock(BdUtc(BdDate, 14));
            var (conn, db) = await CreateBusinessDayEnvAsync();
            await using var _c = conn;
            var cfg = BdConfig();
            await new BusinessDayService(db, cfg).EnsureOutletAsync(1, 1);

            // Nobody touches the API for three cutoffs.
            BdSetClock(BdUtc(BdDate.AddDays(3), 5));
            for (int i = 0; i < 3; i++)
            {
                await using var ctx = BdNewContext(conn);
                await new BusinessDayService(ctx, cfg).EnsureOutletAsync(1, 1);
            }

            var days = await db.OutletBusinessDays.AsNoTracking().Where(d => d.OutletId == 1).OrderBy(d => d.BusinessDate).ToListAsync();
            Assert(days.Count == 4 && days.Select(d => d.BusinessDate).SequenceEqual(Enumerable.Range(0, 4).Select(BdDate.AddDays)),
                $"Skipped dates must be created so none is lost, got {string.Join(",", days.Select(d => d.BusinessDate))}.");
            Assert(days.Take(3).All(d => d.Status == BusinessDayStatuses.PendingClose && d.PendingCloseAtUtc == BusinessDayClock.GetPeriodUtc(d.BusinessDate).EndUtc && d.ClosedAtUtc == null),
                "Every past day must be PENDING_CLOSE at its own cutoff, never CLOSED.");
            Assert(days[3].Status == BusinessDayStatuses.Open, "The current day must be OPEN.");
            var audits = await db.OutletBusinessDayAuditLogs.AsNoTracking().Where(a => a.OutletId == 1).ToListAsync();
            Assert(audits.Count(a => a.Action == "OPENED") == 2 && audits.Count(a => a.Action == BusinessDayStatuses.PendingClose) == 3,
                $"Repeated ensures must audit each transition once, got {string.Join(",", audits.Select(a => $"{a.BusinessDate}:{a.Action}"))}.");

            // The API dies mid-rollover: the transaction never commits, so nothing is half-applied.
            var d3 = BdDate.AddDays(3);
            var d4 = BdDate.AddDays(4);
            BdSetClock(BdUtc(d4, 5));
            await using (var crashed = BdNewContext(conn))
            {
                await using var tx = await crashed.Database.BeginTransactionAsync();
                await crashed.OutletBusinessDays.Where(d => d.OutletId == 1 && d.BusinessDate == d3)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, BusinessDayStatuses.PendingClose));
                // disposed without commit -> rolled back
            }
            Assert((await BdDayAsync(db, 1, d3)).Status == BusinessDayStatuses.Open && !await db.OutletBusinessDays.AnyAsync(d => d.BusinessDate == d4),
                "An uncommitted rollover must leave no partial state.");

            await using (var restarted = BdNewContext(conn))
                await new BusinessDayService(restarted, cfg).EnsureCurrentAsync();
            Assert((await BdDayAsync(db, 1, d3)).Status == BusinessDayStatuses.PendingClose && (await BdDayAsync(db, 1, d4)).Status == BusinessDayStatuses.Open,
                "After restart the next request must complete the rollover.");
            Assert(await db.OutletBusinessDayAuditLogs.CountAsync(a => a.OutletId == 1 && a.BusinessDate == d3 && a.Action == BusinessDayStatuses.PendingClose) == 1,
                "The recovered rollover must be audited exactly once.");
            Assert(await db.OutletBusinessDays.CountAsync(d => d.OutletId == 1 && d.Status == BusinessDayStatuses.Open) == 1, "Exactly one OPEN day per outlet.");

            // A second OPEN day for the same outlet is refused by the database itself.
            bool dup = false;
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO ""OutletBusinessDays"" (""OutletId"", ""BranchId"", ""BusinessDate"", ""Status"", ""OpenedAtUtc"", ""CreatedAtUtc"")
                    VALUES (1, 1, {BdDate.AddDays(9)}, 'OPEN', {DateTime.UtcNow}, {DateTime.UtcNow})");
            }
            catch (SqliteException) { dup = true; }
            Assert(dup, "The filtered unique index must refuse a second OPEN day per outlet.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    // Scenario 13 (+9): a sale made offline before the cutoff syncs after rollover into its original business day.
    private static async Task TestBusinessDay03_OfflineSyncAcrossRollover()
    {
        try
        {
            BdSetClock(BdUtc(BdDate, 23));
            var (conn, db) = await CreateBusinessDayEnvAsync();
            await using var _c = conn;
            var cfg = BdConfig();
            var next = BdDate.AddDays(1);

            await new BusinessDayService(db, cfg).EnsureCurrentAsync(); // what BusinessDayRolloverService does every 5 minutes
            var shift = await BdOpenShiftAsync(db, 1, "cashier1", "bd03-t1-d");
            var sync = CreateTerminalSyncController(db, 1);

            // The network drops; the 23:30 sale and the 23:50 Close Cashier stay in the terminal outbox past 04:00.
            BdSetClock(BdUtc(next, 4, 30));
            Assert(await sync.ReportTerminalSyncStatus(new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 2, OldestUnsyncedAgeSeconds = 5 * 3600 }) is NoContentResult,
                "The terminal sync report must be accepted.");
            var dayD = (await new BusinessDayService(db, cfg).ListAsync(1, 1, 1, BusinessDayStatuses.PendingClose)).Single();
            Assert(dayD.BusinessDate == BdDate, "Day D must be PENDING_CLOSE after 04:00.");
            var dash = await BdDashboardAsync(db, dayD.BusinessDayId);
            Assert(dash.Warnings.Any(w => w.Contains("POS-1 reports 2 unsynchronized record(s) from 2026-11-20 or earlier")) && dash.ReportedUnsyncedTotal == 2,
                $"The pending outbox must be visible on the Close Day dashboard; warnings: {string.Join(" | ", dash.Warnings)}");
            Assert(dash.Blockers.Any(b => b.Contains($"shift #{shift.ShiftId}")), "The still-open D shift must block Close Day.");

            // Reconnect: the outbox replays in order after rollover.
            await BdSyncSaleAsync(db, shift, 1, "cashier1", 1, 400m, BdDate.ToDateTime(new TimeOnly(23, 30)));
            var closeRes = await BdCloseShiftAsync(db, shift, 1, "cashier1", 1400m, BdDate.ToDateTime(new TimeOnly(23, 50)));
            Assert(closeRes is OkObjectResult, $"The replayed Close Cashier must sync after rollover, got {closeRes.GetType().Name}: {(closeRes as ObjectResult)?.Value}.");
            Assert(await sync.ReportTerminalSyncStatus(new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 0 }) is NoContentResult, "Drained report must be accepted.");

            var order = await db.Orders.AsNoTracking().SingleAsync();
            Assert(BusinessDayClock.GetShiftBusinessDate(order.CreatedAt) == BdDate,
                $"The late-synced sale must keep its original business date D, got CreatedAt {order.CreatedAt:yyyy-MM-dd HH:mm}.");

            dash = await BdDashboardAsync(db, dayD.BusinessDayId);
            Assert(dash.SaleCount == 1 && dash.NetSales == 400m && dash.OpenShiftCount == 0 && dash.ReportedUnsyncedTotal == 0 && dash.Warnings.Count == 0,
                $"After sync Day D must include the sale and no pending warnings; warnings: {string.Join(" | ", dash.Warnings)}");

            var z = await BdGenerateZAsync(db, 1, BdDate);
            Assert(z.SaleCount == 1 && z.NetSales == 400m, "The Z-Reading must include the sale synced after rollover.");

            // A D+1 sale belongs to D+1 only.
            var shiftNext = await BdOpenShiftAsync(db, 1, "cashier2", "bd03-t1-d1");
            await BdSyncSaleAsync(db, shiftNext, 1, "cashier2", 2, 250m, next.ToDateTime(new TimeOnly(6, 0)));

            var close = await BdController(db, "manager1", "Manager", branchId: 1).Close(dayD.BusinessDayId, new CloseBusinessDayRequest()) as OkObjectResult;
            Assert(close != null, "Day D must close once synced and Z-Read.");
            var snapshot = await BdDashboardAsync(db, dayD.BusinessDayId);
            Assert(snapshot.SaleCount == 1 && snapshot.NetSales == 400m, "The closed D snapshot must exclude the D+1 sale.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    private static async Task TestBusinessDay04_TerminalSyncStatusEndpoint()
    {
        try
        {
            var nowUtc = BdUtc(BdDate, 14);
            BdSetClock(nowUtc);
            var (conn, db) = await CreateBusinessDayEnvAsync();
            await using var _c = conn;
            var sync = CreateTerminalSyncController(db, 1);

            Assert(await sync.ReportTerminalSyncStatus(new TerminalSyncStatusReportDto { TerminalId = 2, UnsyncedCount = 0 }) is ForbidResult,
                "A terminal must not report for another terminal.");
            foreach (var bad in new[]
            {
                new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = -1 },
                new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 1, FailedCount = 2, OldestUnsyncedAgeSeconds = 10 },
                new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 1 },
                new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 0, OldestUnsyncedAgeSeconds = 10 },
                new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 1, OldestUnsyncedAgeSeconds = -5 },
            })
            {
                Assert(await sync.ReportTerminalSyncStatus(bad) is BadRequestObjectResult, $"Invalid report must be rejected: {System.Text.Json.JsonSerializer.Serialize(bad)}");
            }

            Assert(await sync.ReportTerminalSyncStatus(new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 3, FailedCount = 1, OldestUnsyncedAgeSeconds = 600 }) is NoContentResult, "Valid report must be accepted.");
            BdSetClock(nowUtc.AddMinutes(1));
            Assert(await sync.ReportTerminalSyncStatus(new TerminalSyncStatusReportDto { TerminalId = 1, UnsyncedCount = 1, OldestUnsyncedAgeSeconds = 60 }) is NoContentResult, "Second report must be accepted.");
            var row = await db.TerminalSyncStatuses.AsNoTracking().SingleAsync();
            Assert(row.UnsyncedCount == 1 && row.FailedCount == 0 && row.ReportedAtUtc == nowUtc.AddMinutes(1) && row.OldestUnsyncedAtUtc == nowUtc,
                "Reports must upsert one row per terminal using server time.");

            BdSetClock(nowUtc.AddMinutes(17));
            var day = (await new BusinessDayService(db, BdConfig()).ListAsync(1, 1, 1, BusinessDayStatuses.Open)).Single();
            var dash = await BdDashboardAsync(db, day.BusinessDayId);
            Assert(dash.Terminals.Single(t => t.TerminalId == 1).SyncReportStale && !dash.Terminals.Single(t => t.TerminalId == 2).SyncReportStale && dash.Terminals.Single(t => t.TerminalId == 2).SyncReportedAtUtc == null,
                "A report older than 15 minutes must be flagged stale; terminals that never reported have no report.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    private static async Task TestBusinessDay06_InactiveOutletAndUncoveredActivity()
    {
        try
        {
            BdSetClock(BdUtc(BdDate, 14));
            var (conn, db) = await CreateBusinessDayEnvAsync();
            await using var _c = conn;
            var cfg = BdConfig();
            var next = BdDate.AddDays(1);
            await new BusinessDayService(db, cfg).EnsureCurrentAsync();

            // T1's Z sequence was provisioned to start on D+1 before its D records reached the server.
            db.ZReadingTerminalStates.Add(new ZReadingTerminalState { TerminalId = 1, FirstBusinessDate = next, ConfiguredBy = "test", ConfiguredAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            var s1 = await BdOpenShiftAsync(db, 1, "cashier1", "bd06-t1-d");
            await BdSyncSaleAsync(db, s1, 1, "cashier1", 1, 300m, BdDate.ToDateTime(new TimeOnly(14, 5)));
            Assert(await BdCloseShiftAsync(db, s1, 1, "cashier1", 1300m) is OkObjectResult, "T1 Close Cashier must succeed.");

            // The Annex trades on T4, then T4 and the Annex outlet are deactivated the same evening.
            var s4 = await BdOpenShiftAsync(db, 4, "cashier2", "bd06-t4-d");
            await BdSyncSaleAsync(db, s4, 4, "cashier2", 1, 200m, BdDate.ToDateTime(new TimeOnly(15, 0)));
            Assert(await BdCloseShiftAsync(db, s4, 4, "cashier2", 1200m) is OkObjectResult, "T4 Close Cashier must succeed.");
            await db.SaveChangesAsync();

            BdSetClock(BdUtc(next, 5));
            Assert(await CreateTerminalSyncController(db, 4).ReportTerminalSyncStatus(new TerminalSyncStatusReportDto { TerminalId = 4, UnsyncedCount = 0 }) is NoContentResult, "T4 report must be accepted.");
            await db.Terminals.Where(t => t.TerminalId == 4).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false));
            await db.Outlets.Where(o => o.OutletId == 2).ExecuteUpdateAsync(s => s.SetProperty(o => o.IsActive, false));

            BdSetClock(BdUtc(BdDate.AddDays(2), 5));
            await new BusinessDayService(db, cfg).EnsureCurrentAsync();
            var annexDays = await db.OutletBusinessDays.AsNoTracking().Where(d => d.OutletId == 2).ToListAsync();
            Assert(annexDays.Count == 1 && annexDays[0].Status == BusinessDayStatuses.PendingClose,
                $"A deactivated outlet's OPEN day must roll to PENDING_CLOSE and no new days may be created, got {string.Join(",", annexDays.Select(d => $"{d.BusinessDate}:{d.Status}"))}.");
            var annexDash = await BdDashboardAsync(db, annexDays[0].BusinessDayId);
            Assert(await db.OutletBusinessDays.CountAsync(d => d.OutletId == 2) == 1, "Opening a deactivated outlet's dashboard must not create days.");
            Assert(annexDash.Blockers.Count == 0 && annexDash.Warnings.Any(w => w.Contains("ANX-1 is deactivated") && w.Contains("last sync report was 2026-11-21 05:00 AM")),
                $"A deactivated terminal's activity must be an exception shown in Manila time; warnings: {string.Join(" | ", annexDash.Warnings)}");

            var mainD = await BdDayAsync(db, 1, BdDate);
            var dash = await BdDashboardAsync(db, mainD.BusinessDayId);
            Assert(dash.Blockers.Count == 0 && dash.RequiresExceptionReason
                   && dash.Warnings.Any(w => w.Contains("POS-1 had activity on 2026-11-20, before its Z-Reading sequence starts (2026-11-21)")),
                $"Sales outside any Z sequence must not close silently; warnings: {string.Join(" | ", dash.Warnings)}");
            var noReason = await BdController(db, "manager1", "Manager").Close(mainD.BusinessDayId, new CloseBusinessDayRequest()) as ObjectResult;
            Assert(noReason?.StatusCode == 409, "Uncovered activity must require an exception reason.");
            Assert(await BdController(db, "manager1", "Manager").Close(mainD.BusinessDayId, new CloseBusinessDayRequest { ExceptionReason = "T1 Z sequence started D+1; D sales verified manually" }) is OkObjectResult,
                "With an exception reason the day can be closed.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    private static Task TestBusinessDay05_OutboxSummary()
    {
        var nowUtc = BdUtc(BdDate.AddDays(1), 5); // 05:00 Manila = 21:00 UTC the previous day
        static LocalSyncOutbox Row(string type, string status, DateTime createdAt) => new() { EntityType = type, EntityId = "x", PayloadJson = "{}", Status = status, CreatedAt = createdAt };

        Assert(POS.Client.Services.OutboxSyncSummary.Summarize([Row("Order", "SYNCED", DateTime.UnixEpoch)], nowUtc) == (0, 0, null),
            "A drained outbox reports zero and no age.");

        var summary = POS.Client.Services.OutboxSyncSummary.Summarize(
        [
            Row("Order", "PENDING", BdDate.ToDateTime(new TimeOnly(23, 0))),            // Manila 23:00 = 6h old
            Row("VOID", "NEEDS_ATTENTION", nowUtc.AddHours(-2)),                        // UTC-stamped, 2h old
            Row("SHIFT_CLOSE", "RETRY_PENDING", BdDate.AddDays(1).ToDateTime(new TimeOnly(4, 30))),
            Row("Order", "SYNCED", BdDate.ToDateTime(new TimeOnly(8, 0))),
        ], nowUtc);
        Assert(summary == (3, 1, 6 * 3600L), $"Expected 3 unsynced, 1 failed, oldest 6h (Manila-stamped order), got {summary}.");
        var ancient = POS.Client.Services.OutboxSyncSummary.Summarize([Row("VOID", "NEEDS_ATTENTION", default)], nowUtc);
        Assert(ancient == (1, 1, POS.Client.Services.OutboxSyncSummary.MaxReportableAgeSeconds), "An ancient stuck row must report the capped age the API accepts.");
        return Task.CompletedTask;
    }
}
