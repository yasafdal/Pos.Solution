using POS.Api.Models;
using POS.Api.Services;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Tests;

/// <summary>Dashboard / Sales Report periods use Asia/Manila business days (04:00 cutoff) on Manila-stored Orders.CreatedAt.</summary>
public static partial class Program
{
    private static async Task RunSalesReportTimezoneTestsAsync()
    {
        await RunTestAsync("SR-TZ-01 Dashboard: Today/Month/Year + Average Ticket on Manila business days (23:59, 00:01, 03:59, 04:00, year-end), branch filter, cancelled/voided/unpaid excluded", TestSalesReportTz01_DashboardYearEndBoundaries);
        await RunTestAsync("SR-TZ-02 Dashboard: month-end before 04:00 stays on the previous business day; no paid orders -> zero average", TestSalesReportTz02_DashboardMonthEndAndEmpty);
        await RunTestAsync("SR-TZ-03 Sales Report: DateTo day fully included, business-day bounds, MONTHLY grouping by business date", TestSalesReportTz03_ReportDateRangeAndGrouping);
    }

    private static async Task<(Microsoft.Data.Sqlite.SqliteConnection Conn, TestPosDbContext Db)> CreateSalesTzEnvAsync()
    {
        var (conn, db, _) = await CreateTestEnvAsync();
        db.Branches.Add(new Branch { BranchId = 2, OrganizationId = 1, Name = "North Branch", TaxType = "Non-VAT", IsActive = true });
        db.Categories.Add(new Category { CategoryId = 1, Name = "Meals", IsActive = true });
        db.Products.AddRange(
            new Product { ProductId = 10, CategoryId = 1, Name = "Burger", Price = 100m, ProductType = "Standard", IsActive = true },
            new Product { ProductId = 11, CategoryId = 1, Name = "Fries", Price = 50m, ProductType = "Standard", IsActive = true },
            new Product { ProductId = 12, CategoryId = 1, Name = "Soda", Price = 10m, ProductType = "Standard", IsActive = true });

        var id = 0L;
        void Add(int branchId, DateTime manila, decimal amount, string status = "COMPLETED", string payment = "PAID", int productId = 10, decimal qty = 1, decimal? subtotal = null)
        {
            id++;
            db.Orders.Add(new Order
            {
                OrderId = id, BranchId = branchId, OutletId = 1, TerminalId = 1, OrderNumber = $"TZ-{id:D4}", OrderType = "DINE_IN",
                CashierId = "cashier1", OrderStatus = status, PaymentStatus = payment, Subtotal = subtotal ?? amount,
                DiscountAmount = (subtotal ?? amount) - amount, TotalAmount = amount, CreatedAt = manila
            });
            db.OrderItems.Add(new OrderItem { OrderId = id, ProductId = productId, ProductName = productId switch { 10 => "Burger", 11 => "Fries", _ => "Soda" }, Quantity = qty, UnitPrice = amount / qty, LineTotal = amount });
        }

        Add(1, new DateTime(2022, 6, 1, 12, 0, 0), 10m, productId: 12);     // outside the 5-year window of 2027
        Add(1, new DateTime(2023, 1, 1, 3, 0, 0), 10m, productId: 12);      // business day Dec 31 2022 -> outside too
        Add(1, new DateTime(2023, 1, 1, 4, 0, 0), 10m, productId: 12);      // first business day of the window
        Add(1, new DateTime(2026, 3, 10, 12, 0, 0), 80m, productId: 12);    // 2026, not November
        Add(1, new DateTime(2026, 11, 15, 12, 0, 0), 100m, productId: 12, subtotal: 130m); // November, 30 discount

        Add(1, new DateTime(2026, 11, 30, 22, 0, 0), 50m);                  // business day Nov 30
        Add(1, new DateTime(2026, 12, 1, 1, 0, 0), 70m);                    // 01:00 -> still business day Nov 30
        Add(1, new DateTime(2026, 12, 31, 23, 59, 0), 100m);                // 11:59 PM -> Dec 31
        Add(1, new DateTime(2027, 1, 1, 0, 1, 0), 200m);                    // 12:01 AM -> still Dec 31 (before 04:00)
        Add(1, new DateTime(2027, 1, 1, 3, 59, 0), 300m);                   // 03:59 -> Dec 31
        Add(1, new DateTime(2027, 1, 1, 4, 0, 0), 400m, qty: 2);            // 04:00 -> Jan 1
        Add(1, new DateTime(2027, 1, 1, 9, 0, 0), 600m, productId: 11);     // Jan 1
        Add(1, new DateTime(2027, 1, 1, 10, 0, 0), 1000m, status: "CANCELLED", qty: 99);
        Add(1, new DateTime(2027, 1, 1, 10, 5, 0), 1000m, status: "VOIDED", qty: 99);
        Add(1, new DateTime(2027, 1, 1, 10, 10, 0), 1000m, payment: "PENDING", status: "PENDING", qty: 99);
        Add(2, new DateTime(2027, 1, 1, 11, 0, 0), 5000m);                  // other branch, Jan 1
        Add(1, new DateTime(2027, 1, 2, 5, 0, 0), 9000m);                   // after "now" in SR-TZ-01 -> never counted
        await db.SaveChangesAsync();
        return (conn, db);
    }

    private static async Task TestSalesReportTz01_DashboardYearEndBoundaries()
    {
        var (conn, db) = await CreateSalesTzEnvAsync();
        await using var _ = conn;
        try
        {
            // Now = Jan 1 2027 13:00 Manila (05:00 UTC). The old code read 23:59/00:01/03:59 Manila as UTC (+8h) and put them in "today".
            BdSetClock(BdUtc(new DateOnly(2027, 1, 1), 13));
            var service = new SalesReportService(db);

            var b1 = await service.GetDashboardSummaryAsync(1);
            Assert(b1.TodaySales == 1000m && b1.TodayOrdersCount == 2, $"Today (branch 1) must be the 04:00 and 09:00 sales only, got {b1.TodaySales}/{b1.TodayOrdersCount}.");
            Assert(b1.TodayAverageOrderValue == 500m, $"Today's average ticket must be 1000/2, got {b1.TodayAverageOrderValue}.");
            Assert(b1.ThisMonthSales == 1000m && b1.ThisMonthOrdersCount == 2 && b1.ThisMonthAverageOrderValue == 500m, "January must exclude the Dec 31 business-day sales.");
            Assert(b1.ThisYearSales == 1000m && b1.ThisYearOrdersCount == 2 && b1.ThisYearAverageOrderValue == 500m, "2027 must exclude 23:59, 00:01 and 03:59 (business day Dec 31 2026).");

            var dec31 = b1.DailySalesTrend.Single(d => d.Key == "2026-12-31");
            var jan1 = b1.DailySalesTrend.Single(d => d.Key == "2027-01-01");
            Assert(dec31.NetSales == 600m && dec31.TransactionCount == 3, $"Dec 31 business day = 23:59 + 00:01 + 03:59, got {dec31.NetSales}/{dec31.TransactionCount}.");
            Assert(jan1.NetSales == 1000m && jan1.TransactionCount == 2, "Jan 1 trend must match the Today card.");
            Assert(b1.DailySalesTrend.All(d => string.CompareOrdinal(d.Key, "2026-12-26") >= 0), "Daily trend covers the last 7 business days.");
            Assert(b1.MonthlySalesTrend.Count == 1 && b1.MonthlySalesTrend[0].Key == "2027-01" && b1.MonthlySalesTrend[0].NetSales == b1.ThisMonthSales, "Monthly trend must match the This month card.");
            var y2026 = b1.YearlySalesTrend.Single(y => y.Key == "2026");
            var y2027 = b1.YearlySalesTrend.Single(y => y.Key == "2027");
            Assert(y2026.NetSales == 900m && y2026.TransactionCount == 7, $"2026 = 80+100+50+70+100+200+300, got {y2026.NetSales}/{y2026.TransactionCount}.");
            Assert(b1.YearlySalesTrend.Select(y => y.Key).SequenceEqual(new[] { "2023", "2026", "2027" }) && b1.YearlySalesTrend[0].TransactionCount == 1,
                "5-year window starts at the 2023-01-01 04:00 business day: 2022 and 2023-01-01 03:00 are excluded.");
            Assert(y2027.NetSales == b1.ThisYearSales && y2027.TransactionCount == b1.ThisYearOrdersCount, "Yearly trend must match the This year card.");

            var top = b1.TopSellingProductsPerCategory.Single().TopProducts;
            Assert(top.Single(p => p.ProductId == 10).QuantitySold == 8m, "Burger qty = paid branch-1 orders only (cancelled/voided/unpaid 99s excluded), incl. the future-dated one.");
            Assert(top.Single(p => p.ProductId == 11).QuantitySold == 1m && top.Single(p => p.ProductId == 11).TotalRevenue == 600m, "Fries revenue aggregated in the database.");
            Assert(b1.ActiveProductsCount == 3 && b1.ActiveCategoriesCount == 1, "Products/categories counts are unchanged.");

            var all = await service.GetDashboardSummaryAsync(null);
            Assert(all.TodaySales == 6000m && all.TodayOrdersCount == 3 && all.TodayAverageOrderValue == 2000m, $"All branches today = 400+600+5000 / 3, got {all.TodaySales}/{all.TodayOrdersCount}/{all.TodayAverageOrderValue}.");
            var b2 = await service.GetDashboardSummaryAsync(2);
            Assert(b2.TodaySales == 5000m && b2.ThisYearOrdersCount == 1 && b2.ThisYearAverageOrderValue == 5000m, "Branch 2 sees only its own sale.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    private static async Task TestSalesReportTz02_DashboardMonthEndAndEmpty()
    {
        var (conn, db) = await CreateSalesTzEnvAsync();
        await using var _ = conn;
        try
        {
            // Now = Dec 1 2026 02:00 Manila: still business day Nov 30.
            BdSetClock(BdUtc(new DateOnly(2026, 12, 1), 2));
            var service = new SalesReportService(db);

            var b1 = await service.GetDashboardSummaryAsync(1);
            Assert(b1.TodaySales == 120m && b1.TodayOrdersCount == 2 && b1.TodayAverageOrderValue == 60m, $"Nov 30 22:00 + Dec 1 01:00 are today (Nov 30), got {b1.TodaySales}/{b1.TodayOrdersCount}/{b1.TodayAverageOrderValue}.");
            // Distinct periods: Today 120/2, November 220/3 (paid TotalAmount, not the 130 pre-discount subtotal), 2026 300/4.
            Assert(b1.ThisMonthSales == 220m && b1.ThisMonthOrdersCount == 3 && b1.ThisMonthAverageOrderValue == 73.33m,
                $"Before 04:00 on Dec 1 the month is still November; 220/3 rounds to 73.33, got {b1.ThisMonthSales}/{b1.ThisMonthOrdersCount}/{b1.ThisMonthAverageOrderValue}.");
            Assert(b1.ThisYearSales == 300m && b1.ThisYearOrdersCount == 4 && b1.ThisYearAverageOrderValue == 75m,
                $"2026 to date excludes later (future) orders, got {b1.ThisYearSales}/{b1.ThisYearOrdersCount}/{b1.ThisYearAverageOrderValue}.");
            var nov = b1.MonthlySalesTrend.Single(m => m.Key == "2026-11");
            Assert(nov.NetSales == 220m && nov.GrossSales == 250m, "Monthly trend: net = paid TotalAmount, gross = Subtotal.");
            Assert(b1.MonthlySalesTrend.Select(m => m.Key).SequenceEqual(new[] { "2026-03", "2026-11" }), "Monthly trend shows March and November only.");

            var empty = await service.GetDashboardSummaryAsync(99);
            Assert(empty.TodaySales == 0m && empty.TodayOrdersCount == 0 && empty.TodayAverageOrderValue == 0m
                && empty.ThisMonthAverageOrderValue == 0m && empty.ThisYearAverageOrderValue == 0m, "No paid orders -> zero averages, no division by zero.");
            Assert(empty.DailySalesTrend.Count == 0 && empty.TopSellingProductsPerCategory.Count == 0, "No paid orders -> empty trends and top products.");
        }
        finally
        {
            BusinessDayClock.ResetProviders();
        }
    }

    private static async Task TestSalesReportTz03_ReportDateRangeAndGrouping()
    {
        var (conn, db) = await CreateSalesTzEnvAsync();
        await using var _ = conn;
        var service = new SalesReportService(db);

        // The web date picker sends DateTo at 00:00; the whole Dec 31 business day must be included (it used to be dropped).
        var dec31 = await service.GenerateReportAsync(new SalesReportRequestDto { BranchId = 1, DateFrom = new DateTime(2026, 12, 31), DateTo = new DateTime(2026, 12, 31) });
        Assert(dec31.CompletedTransactionsCount == 3 && dec31.GrossSales == 600m, $"Dec 31 = 23:59 + 00:01 + 03:59, got {dec31.CompletedTransactionsCount}/{dec31.GrossSales}.");

        var range = await service.GenerateReportAsync(new SalesReportRequestDto
        {
            BranchId = 1, DateFrom = new DateTime(2026, 12, 1), DateTo = new DateTime(2027, 1, 1), Grouping = "MONTHLY"
        });
        Assert(range.CompletedTransactionsCount == 5, $"Dec 1 04:00 .. Jan 2 04:00 excludes Dec 1 01:00 (Nov 30) and Jan 2 05:00, got {range.CompletedTransactionsCount}.");
        var dec = range.Breakdown.Single(b => b.Key == "2026-12");
        var jan = range.Breakdown.Single(b => b.Key == "2027-01");
        Assert(dec.TransactionCount == 3 && jan.TransactionCount == 2, $"MONTHLY uses business dates (00:01/03:59 on Jan 1 belong to December), got Dec {dec.TransactionCount} / Jan {jan.TransactionCount}.");

        var weekly = await service.GenerateReportAsync(new SalesReportRequestDto
        {
            BranchId = 1, DateFrom = new DateTime(2026, 12, 28), DateTo = new DateTime(2027, 1, 3), Grouping = "WEEKLY"
        });
        Assert(weekly.Breakdown.Count == 1 && weekly.Breakdown[0].Key == "2026-W53" && weekly.Breakdown[0].TransactionCount == 6,
            $"Dec 28 2026 - Jan 3 2027 is one ISO week (2026-W53), got {string.Join(", ", weekly.Breakdown.Select(b => $"{b.Key}:{b.TransactionCount}"))}.");

        var localKind = await service.GenerateReportAsync(new SalesReportRequestDto
        {
            BranchId = 1, DateFrom = new DateTime(2026, 12, 31, 16, 30, 0, DateTimeKind.Utc).ToLocalTime(),
            DateTo = new DateTime(2026, 12, 31, 16, 30, 0, DateTimeKind.Utc).ToLocalTime()
        });
        Assert(localKind.CompletedTransactionsCount == 2, "A server-local instant is converted to its Manila date (Jan 1) whatever the host time zone.");

        var utcInstant = await service.GenerateReportAsync(new SalesReportRequestDto
        {
            BranchId = 1, DateFrom = DateTime.SpecifyKind(new DateTime(2026, 12, 31, 16, 30, 0), DateTimeKind.Utc), // = Jan 1 00:30 Manila
            DateTo = DateTime.SpecifyKind(new DateTime(2026, 12, 31, 16, 30, 0), DateTimeKind.Utc)
        });
        Assert(utcInstant.CompletedTransactionsCount == 2 && utcInstant.GrossSales == 1000m, "An explicit UTC instant is converted to its Manila date (Jan 1) first.");
    }
}
