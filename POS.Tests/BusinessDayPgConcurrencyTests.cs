using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using POS.Api.Models;
using POS.Api.Services;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Tests;

/// <summary>
/// Real PostgreSQL concurrency for outlet business days. Runs only when POS_BD_PG_TEST_CONNECTION is set (server/credentials only);
/// it always creates and drops the dedicated database posdb_bd_test and never connects to any other application database.
/// </summary>
public static partial class Program
{
    private const string BdPgTestDatabase = "posdb_bd_test";

    private static async Task RunBusinessDayPgConcurrencyTestAsync()
    {
        var baseCs = Environment.GetEnvironmentVariable("POS_BD_PG_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(baseCs))
        {
            Console.WriteLine("[SKIP] BD-PG PostgreSQL concurrency: set POS_BD_PG_TEST_CONNECTION to run against a temporary posdb_bd_test database.");
            return;
        }
        await RunTestAsync("BD-PG PostgreSQL (temporary posdb_bd_test): simultaneous initialization, concurrent Close Day, DB constraints/triggers, crash mid-rollover, post-Z sales accepted by Z guards",
            () => TestBusinessDayPgAsync(baseCs));
    }

    private static async Task TestBusinessDayPgAsync(string baseCs)
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true); // same as POS.Api startup
        var testCsb = new NpgsqlConnectionStringBuilder(baseCs) { Database = BdPgTestDatabase, MaxPoolSize = 60 };
        var adminCsb = new NpgsqlConnectionStringBuilder(baseCs) { Database = "postgres", Pooling = false };
        if (testCsb.Database != BdPgTestDatabase) throw new InvalidOperationException("Refusing to run outside posdb_bd_test.");
        Console.WriteLine($"    BD-PG using {testCsb.Host}:{testCsb.Port}/{testCsb.Database} (temporary)");

        string dropSql = $"DROP DATABASE IF EXISTS \"{BdPgTestDatabase}\" WITH (FORCE)";
        await BdPgExecAsync(adminCsb.ConnectionString, dropSql);
        await BdPgExecAsync(adminCsb.ConnectionString, $"CREATE DATABASE \"{BdPgTestDatabase}\"");
        try
        {
            var options = new DbContextOptionsBuilder<PosDbContext>().UseNpgsql(testCsb.ConnectionString).Options;
            PosDbContext NewCtx() => new(options);
            var cfg = BdConfig();
            await BdPgCreateSchemaAsync(NewCtx, testCsb.ConnectionString);
            await BdPgSeedAsync(NewCtx);

            // Scenario 11: many terminals/requests initialize the same business day at the same instant.
            BdSetClock(BdUtc(BdDate, 14));
            var errors = await BdPgParallelAsync(12, async i =>
            {
                await using var c = NewCtx();
                var svc = new BusinessDayService(c, cfg);
                if (i % 2 == 0) await svc.EnsureOutletAsync(1, 1); else await svc.EnsureCurrentAsync();
            });
            Assert(errors.Count == 0, "Simultaneous initialization must not fail: " + string.Join(" | ", errors));
            await using (var db = NewCtx())
            {
                Assert(await db.OutletBusinessDays.CountAsync() == 2 && await db.OutletBusinessDays.AllAsync(d => d.Status == BusinessDayStatuses.Open && d.BusinessDate == BdDate),
                    "Simultaneous initialization must create exactly one OPEN day per outlet.");
                Assert(await db.OutletBusinessDayAuditLogs.CountAsync() == 2, "Only the winning request may audit OPENED.");
            }

            // Simultaneous rollover across three missed cutoffs.
            BdSetClock(BdUtc(BdDate.AddDays(3), 5));
            errors = await BdPgParallelAsync(12, async i =>
            {
                await using var c = NewCtx();
                await new BusinessDayService(c, cfg).EnsureCurrentAsync();
            });
            Assert(errors.Count == 0, "Simultaneous rollover must not fail: " + string.Join(" | ", errors));
            await BdPgAssertConsistentAsync(NewCtx, BdDate.AddDays(3), expectedDaysPerOutlet: 4);

            // Concurrent Close Day for the idle Annex outlet (scenario 8 under real locking).
            long annexId;
            await using (var db = NewCtx()) annexId = (await db.OutletBusinessDays.SingleAsync(d => d.OutletId == 2 && d.BusinessDate == BdDate)).BusinessDayId;
            var closeResults = new System.Collections.Concurrent.ConcurrentBag<CloseBusinessDayResultDto>();
            errors = await BdPgParallelAsync(10, async i =>
            {
                await using var c = NewCtx();
                closeResults.Add(await new BusinessDayService(c, cfg).CloseAsync(annexId, null, $"manager{i}"));
            });
            Assert(errors.Count == 0, "Concurrent Close Day requests must not fail: " + string.Join(" | ", errors));
            var winner = closeResults.Where(r => !r.AlreadyClosed).ToList();
            Assert(winner.Count == 1 && closeResults.Count(r => r.AlreadyClosed) == 9 && closeResults.All(r => r.Day.ClosedBy == winner[0].Day.ClosedBy),
                $"Exactly one concurrent Close Day may win (winners={winner.Count}).");
            await using (var db = NewCtx())
                Assert(await db.OutletBusinessDayAuditLogs.CountAsync(a => a.BusinessDayId == annexId && a.Action == BusinessDayStatuses.Closed) == 1, "Concurrent Close Day must audit once.");

            // Database-level protection, independent of the application.
            await using (var conn = new NpgsqlConnection(testCsb.ConnectionString))
            {
                await conn.OpenAsync();
                long pendingId = await BdPgScalarAsync(conn, $@"SELECT ""BusinessDayId"" FROM ""OutletBusinessDays"" WHERE ""OutletId"" = 1 AND ""BusinessDate"" = '{BdDate:yyyy-MM-dd}'");
                string ins(string date, string status, string closed = "NULL, NULL") =>
                    $@"INSERT INTO ""OutletBusinessDays"" (""OutletId"",""BranchId"",""BusinessDate"",""Status"",""OpenedAtUtc"",""ClosedAtUtc"",""ClosedBy"",""CreatedAtUtc"") VALUES (1,1,'{date}','{status}',now(),{closed},now())";
                var checks = new (string Name, string Sql, string State)[]
                {
                    ("duplicate outlet/date", ins($"{BdDate:yyyy-MM-dd}", "PENDING_CLOSE"), "23505"),
                    ("second OPEN day", ins($"{BdDate.AddDays(20):yyyy-MM-dd}", "OPEN"), "23505"),
                    ("unknown status", ins($"{BdDate.AddDays(21):yyyy-MM-dd}", "DONE"), "23514"),
                    ("CLOSED without closer", ins($"{BdDate.AddDays(22):yyyy-MM-dd}", "CLOSED"), "23514"),
                    ("OPEN with closer", ins($"{BdDate.AddDays(23):yyyy-MM-dd}", "PENDING_CLOSE", "now(), 'x'"), "23514"),
                    ("PENDING_CLOSE with close time only", ins($"{BdDate.AddDays(24):yyyy-MM-dd}", "PENDING_CLOSE", "now(), NULL"), "23514"),
                    ("close an OPEN day directly", @"UPDATE ""OutletBusinessDays"" SET ""Status"" = 'CLOSED', ""ClosedAtUtc"" = now(), ""ClosedBy"" = 'x' WHERE ""OutletId"" = 1 AND ""Status"" = 'OPEN'", "23514"),
                    ("rewrite opening time", $@"UPDATE ""OutletBusinessDays"" SET ""OpenedAtUtc"" = now() WHERE ""BusinessDayId"" = {pendingId}", "23514"),
                    ("truncate days", @"TRUNCATE ""OutletBusinessDays"" CASCADE", "23514"),
                    ("truncate audit", @"TRUNCATE ""OutletBusinessDayAuditLogs""", "23514"),
                    ("edit CLOSED day", $@"UPDATE ""OutletBusinessDays"" SET ""CloseExceptionReason"" = 'x' WHERE ""BusinessDayId"" = {annexId}", "23514"),
                    ("reopen CLOSED day", $@"UPDATE ""OutletBusinessDays"" SET ""Status"" = 'PENDING_CLOSE', ""ClosedAtUtc"" = NULL, ""ClosedBy"" = NULL WHERE ""BusinessDayId"" = {annexId}", "23514"),
                    ("reopen PENDING_CLOSE day", $@"UPDATE ""OutletBusinessDays"" SET ""Status"" = 'OPEN' WHERE ""BusinessDayId"" = {pendingId}", "23514"),
                    ("move day to another date", $@"UPDATE ""OutletBusinessDays"" SET ""BusinessDate"" = '{BdDate.AddDays(30):yyyy-MM-dd}' WHERE ""BusinessDayId"" = {pendingId}", "23514"),
                    ("delete a day", $@"DELETE FROM ""OutletBusinessDays"" WHERE ""BusinessDayId"" = {pendingId}", "23514"),
                    ("edit audit", @"UPDATE ""OutletBusinessDayAuditLogs"" SET ""PerformedBy"" = 'x'", "23514"),
                    ("delete audit", @"DELETE FROM ""OutletBusinessDayAuditLogs""", "23514"),
                    ("negative sync count", @"INSERT INTO ""TerminalSyncStatuses"" VALUES (1, -1, 0, NULL, now())", "23514"),
                };
                foreach (var (name, sql, state) in checks)
                {
                    var actual = await BdPgSqlStateAsync(conn, sql);
                    Assert(actual == state, $"DB must refuse '{name}' with {state}, got {actual ?? "success"}.");
                }
            }

            // Scenario 12: the API dies mid-rollover (connection dropped inside the transaction); recovery is clean and audited once.
            var d3 = BdDate.AddDays(3);
            var d4 = BdDate.AddDays(4);
            BdSetClock(BdUtc(d4, 5));
            var crashCs = new NpgsqlConnectionStringBuilder(testCsb.ConnectionString) { Pooling = false }.ConnectionString;
            await using (var crash = new NpgsqlConnection(crashCs))
            {
                await crash.OpenAsync();
                await using var tx = await crash.BeginTransactionAsync();
                await new NpgsqlCommand($@"UPDATE ""OutletBusinessDays"" SET ""Status"" = 'PENDING_CLOSE', ""PendingCloseAtUtc"" = now() WHERE ""OutletId"" = 1 AND ""BusinessDate"" = '{d3:yyyy-MM-dd}'", crash, tx).ExecuteNonQueryAsync();
                // disposed without commit: the server rolls the transaction back when the connection closes
            }
            errors = await BdPgParallelAsync(6, async i =>
            {
                await using var c = NewCtx();
                await new BusinessDayService(c, cfg).EnsureCurrentAsync();
            });
            Assert(errors.Count == 0, "Recovery after a crash must not fail: " + string.Join(" | ", errors));
            await BdPgAssertConsistentAsync(NewCtx, d4, expectedDaysPerOutlet: 5);

            // Z guards stay installed: a finalized period is immutable, while sales after the cutoff are accepted (no terminal lock).
            BdSetClock(BdUtc(d4, 14));
            CashDrawerShiftDto shiftD4;
            long d4OrderId;
            await using (var db = NewCtx())
            {
                shiftD4 = await BdOpenShiftAsync(db, 1, "cashier1", "bdpg-t1-d4");
                await BdSyncSaleAsync(db, shiftD4, 1, "cashier1", 1, 500m, d4.ToDateTime(new TimeOnly(14, 5)));
                Assert(await BdCloseShiftAsync(db, shiftD4, 1, "cashier1", 1500m) is Microsoft.AspNetCore.Mvc.OkObjectResult, "PG Close Cashier must succeed.");
                d4OrderId = (await db.Orders.AsNoTracking().SingleAsync()).OrderId;
            }
            var d5 = d4.AddDays(1);
            BdSetClock(BdUtc(d5, 5));
            await using (var db = NewCtx())
            {
                await ZReadingService.EnsureTerminalBaselineProvisionedAsync(db, 1, "bd-pg-test", null, d4);
                var z = await BdGenerateZAsync(db, 1, d4);
                Assert(z.ZNumber == 1 && z.NetSales == 500m, "PG Z-Reading for D+4 must succeed after the cutoff.");
                Assert(await db.Terminals.AllAsync(t => t.ClosedBusinessDate == null), "PG Z-Reading must not lock the terminal.");
            }
            long d5OrderId;
            await using (var db = NewCtx())
            {
                var shiftD5 = await BdOpenShiftAsync(db, 1, "cashier2", "bdpg-t1-d5");
                await BdSyncSaleAsync(db, shiftD5, 1, "cashier2", 2, 250m, d5.ToDateTime(new TimeOnly(5, 5)));
                d5OrderId = (await db.Orders.AsNoTracking().SingleAsync(o => o.OrderId != d4OrderId)).OrderId;
            }
            await using (var conn = new NpgsqlConnection(testCsb.ConnectionString))
            {
                await conn.OpenAsync();
                var finalized = await BdPgSqlStateAsync(conn, $@"UPDATE ""Orders"" SET ""TotalAmount"" = ""TotalAmount"" WHERE ""OrderId"" = {d4OrderId}");
                Assert(finalized == "23514", $"A sale inside a finalized Z period must be immutable at DB level, got {finalized ?? "success"}.");
                var current = await BdPgSqlStateAsync(conn, $@"UPDATE ""Orders"" SET ""TotalAmount"" = ""TotalAmount"" WHERE ""OrderId"" = {d5OrderId}");
                Assert(current == null, $"A sale after the Z period must stay writable, got {current}.");
            }

            // Close Day on PostgreSQL reads the verified Z snapshot.
            await using (var db = NewCtx())
            {
                var svc = new BusinessDayService(db, cfg);
                var dayD4 = await db.OutletBusinessDays.AsNoTracking().SingleAsync(d => d.OutletId == 1 && d.BusinessDate == d4);
                var dash = await svc.DashboardAsync(dayD4.BusinessDayId);
                Assert(dash.Blockers.Count == 0 && dash.ZReadingsCompleted == 1 && dash.NetSales == 500m && !dash.TotalsProvisional,
                    $"PG Close Day dashboard must use the Z snapshot; blockers: {string.Join(" | ", dash.Blockers)}");
                var closed = await svc.CloseAsync(dayD4.BusinessDayId, null, "manager1");
                Assert(closed.Day.Status == BusinessDayStatuses.Closed, "PG Close Day must succeed.");
            }

            // Sales dashboard / report on PostgreSQL: business-day GROUP BY + decimal SUM translate, Manila bounds hold.
            await using (var db = NewCtx())
            {
                // 00:30 on D+6 is still business day D+5 (before 04:00): PG must shift it with AddHours(-4).Date.
                db.Orders.Add(new Order
                {
                    BranchId = 1, OutletId = 1, TerminalId = 1, OrderNumber = "BDPG-0030", OrderType = "DINE_IN", CashierId = "cashier2",
                    OrderStatus = "COMPLETED", PaymentStatus = "PAID", Subtotal = 100m, TotalAmount = 100m, CreatedAt = d5.AddDays(1).ToDateTime(new TimeOnly(0, 30))
                });
                await db.SaveChangesAsync();
                var sales = new SalesReportService(db);
                var summary = await sales.GetDashboardSummaryAsync(1);
                Assert(summary.TodaySales == 350m && summary.TodayOrdersCount == 2 && summary.TodayAverageOrderValue == 175m,
                    $"PG dashboard today = D+5 05:05 + D+6 00:30, got {summary.TodaySales}/{summary.TodayOrdersCount}.");
                Assert(summary.ThisYearSales == 850m && summary.ThisYearOrdersCount == 3 && summary.ThisYearAverageOrderValue == 283.33m,
                    $"PG dashboard year = 500 + 250 + 100 over 3 orders, got {summary.ThisYearSales}/{summary.ThisYearOrdersCount}/{summary.ThisYearAverageOrderValue}.");
                Assert(summary.DailySalesTrend.Single(t => t.Key == d4.ToString("yyyy-MM-dd")).NetSales == 500m, "PG daily trend groups by business date.");
                Assert(summary.TopSellingProductsPerCategory.SelectMany(c => c.TopProducts).Sum(p => p.OrderCount) == 2, "PG top products aggregate in SQL.");
                var report = await sales.GenerateReportAsync(new SalesReportRequestDto { BranchId = 1, DateFrom = d4.ToDateTime(TimeOnly.MinValue), DateTo = d4.ToDateTime(TimeOnly.MinValue) });
                Assert(report.CompletedTransactionsCount == 1 && report.NetSales == 500m, "PG report includes the whole DateTo business day.");
            }
        }
        finally
        {
            BusinessDayClock.ResetProviders();
            NpgsqlConnection.ClearAllPools();
            await BdPgExecAsync(adminCsb.ConnectionString, dropSql);
        }
    }

    private static async Task BdPgCreateSchemaAsync(Func<PosDbContext> newCtx, string cs)
    {
        await using (var db = newCtx())
        {
            await db.Database.EnsureCreatedAsync();
            // Replace the EF-model tables with the production DDL so its constraints and triggers are what is tested.
            await db.Database.ExecuteSqlRawAsync(@"DROP TABLE ""TerminalSyncStatuses"", ""OutletBusinessDayAuditLogs"", ""OutletBusinessDays""");
        }
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        POS.Api.MigrationRunner.ApplyBusinessDaySchema(conn);

        // Z-Reading schema + period guards, as deployed manually in production (dry-run ROLLBACK turned into a commit, test DB only).
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "POS.Api", "Sql", "z-reading.sql"))) root = Path.GetDirectoryName(root) ?? throw new FileNotFoundException("POS.Api/Sql not found");
        foreach (var file in new[] { "z-reading.sql", "z-reading-period-guards.sql" })
        {
            var sql = Regex.Replace(File.ReadAllText(Path.Combine(root, "POS.Api", "Sql", file)), @"(?im)^\s*(ROLLBACK|BEGIN|COMMIT)\s*;.*$|^\s*SET LOCAL .*$", "");
            await using var tx = await conn.BeginTransactionAsync();
            await new NpgsqlCommand(sql, conn, tx).ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        Assert(await BdPgScalarAsync(conn, "SELECT public.pos_z_guards_ready()::int") == 1, "Z guards must be installed in the test database.");
        Assert(await BdPgScalarAsync(conn, "SELECT count(*) FROM pg_trigger WHERE tgname IN ('pos_bd_guard_business_day', 'pos_bd_guard_audit') AND NOT tgisinternal") == 2,
            "Business-day guard triggers must be installed.");
    }

    private static async Task BdPgSeedAsync(Func<PosDbContext> newCtx)
    {
        await using var db = newCtx();
        db.Organizations.Add(new Organization { OrganizationId = 1, Code = "DEFAULT", Name = "Default Organization", IsActive = true, CreatedAtUtc = DateTime.UtcNow });
        db.Branches.Add(new Branch { BranchId = 1, OrganizationId = 1, Name = "Main Branch", TaxType = "Non-VAT", IsActive = true });
        db.Outlets.AddRange(
            new Outlet { OutletId = 1, BranchId = 1, OutletCode = "MAIN", Name = "Main", IsActive = true },
            new Outlet { OutletId = 2, BranchId = 1, OutletCode = "ANNEX", Name = "Annex", IsActive = true });
        db.Terminals.AddRange(
            new Terminal { TerminalId = 1, BranchId = 1, OutletId = 1, TerminalCode = "POS-1", Name = "Counter 1", IsActive = true },
            new Terminal { TerminalId = 2, BranchId = 1, OutletId = 1, TerminalCode = "POS-2", Name = "Counter 2", IsActive = true },
            new Terminal { TerminalId = 3, BranchId = 1, OutletId = 1, TerminalCode = "POS-3", Name = "Counter 3", IsActive = true },
            new Terminal { TerminalId = 4, BranchId = 1, OutletId = 2, TerminalCode = "ANX-1", Name = "Annex 1", IsActive = true });
        db.Users.AddRange(
            new User { UserId = 1, Username = "cashier1", Role = "Cashier", PinCode = "1111", PasswordHash = "x" },
            new User { UserId = 2, Username = "cashier2", Role = "Cashier", PinCode = "2222", PasswordHash = "x" },
            new User { UserId = 3, Username = "manager1", Role = "Manager", PinCode = "9999", PasswordHash = "x" });
        db.InvoiceSequences.Add(new InvoiceSequence
        {
            TerminalId = 1, SeriesCode = "BD1-2026", Prefix = "BD1", StartingNumber = 1, EndingNumber = 100000, LastIssuedNumber = 0, PaddingLength = 6, IsActive = true
        });
        await db.SaveChangesAsync();
    }

    // Every outlet: one row per date up to `current`, exactly one OPEN (the current date), past days PENDING_CLOSE/CLOSED, each transition audited once.
    private static async Task BdPgAssertConsistentAsync(Func<PosDbContext> newCtx, DateOnly current, int expectedDaysPerOutlet)
    {
        await using var db = newCtx();
        foreach (var outletId in new[] { 1, 2 })
        {
            var days = await db.OutletBusinessDays.AsNoTracking().Where(d => d.OutletId == outletId).OrderBy(d => d.BusinessDate).ToListAsync();
            Assert(days.Count == expectedDaysPerOutlet && days.Select(d => d.BusinessDate).Distinct().Count() == days.Count,
                $"Outlet {outletId}: expected {expectedDaysPerOutlet} distinct days, got {days.Count}.");
            Assert(days.Count(d => d.Status == BusinessDayStatuses.Open) == 1 && days.Last().Status == BusinessDayStatuses.Open && days.Last().BusinessDate == current,
                $"Outlet {outletId}: exactly one OPEN day, the current one.");
            Assert(days.SkipLast(1).All(d => d.Status is BusinessDayStatuses.PendingClose or BusinessDayStatuses.Closed), $"Outlet {outletId}: past days must never be OPEN.");
        }
        var duplicates = await db.OutletBusinessDayAuditLogs.AsNoTracking()
            .GroupBy(a => new { a.BusinessDayId, a.Action }).Where(g => g.Count() > 1).Select(g => g.Key).ToListAsync();
        Assert(duplicates.Count == 0, $"Each transition must be audited once, duplicates: {string.Join(",", duplicates)}");
    }

    private static async Task<List<string>> BdPgParallelAsync(int count, Func<int, Task> body)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            try { await body(i); }
            catch (Exception ex) { errors.Add($"#{i}: {ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}"); }
        })).ToList();
        gate.SetResult();
        await Task.WhenAll(tasks);
        return errors.ToList();
    }

    private static async Task BdPgExecAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await new NpgsqlCommand(sql, conn).ExecuteNonQueryAsync();
    }

    private static async Task<long> BdPgScalarAsync(NpgsqlConnection conn, string sql) =>
        Convert.ToInt64(await new NpgsqlCommand(sql, conn).ExecuteScalarAsync());

    private static async Task<string?> BdPgSqlStateAsync(NpgsqlConnection conn, string sql)
    {
        try { await new NpgsqlCommand(sql, conn).ExecuteNonQueryAsync(); return null; }
        catch (PostgresException ex) { return ex.SqlState; }
    }
}
