using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using POS.Api.Models;
using POS.Shared.Interfaces;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Api.Services;

public class SalesReportService(PosDbContext context) : ISalesReportService
{
    public async Task<SalesReportResponseDto> GenerateReportAsync(SalesReportRequestDto request, CancellationToken cancellationToken = default)
    {
        var query = context.Orders.AsNoTracking()
            .AsSingleQuery()
            .Include(o => o.Payments)
            .Include(o => o.OrderItems)
            .Where(o => o.OrderStatus != "CANCELLED");

        // DateFrom/DateTo are business dates picked in Asia/Manila. CreatedAt is Manila wall-clock time, so the range is
        // [DateFrom 04:00, day after DateTo 04:00) - the whole DateTo day included, same cutoff as the DAILY grouping and Z-Reading.
        if (request.DateFrom.HasValue)
        {
            var from = BusinessDayClock.GetPeriodLocal(ManilaDate(request.DateFrom.Value)).StartLocal;
            query = query.Where(o => o.CreatedAt >= from);
        }

        if (request.DateTo.HasValue)
        {
            var toExclusive = BusinessDayClock.GetPeriodLocal(ManilaDate(request.DateTo.Value)).EndLocal;
            query = query.Where(o => o.CreatedAt < toExclusive);
        }

        if (request.BranchId.HasValue)
            query = query.Where(o => o.BranchId == request.BranchId.Value);

        if (request.OutletId.HasValue)
        {
            int outletIdFilter = request.OutletId.Value;
            query = query.Where(o => o.OutletId == outletIdFilter
                || context.Terminals.Any(t => t.TerminalId == o.TerminalId && t.OutletId == outletIdFilter));
        }

        if (request.TerminalId.HasValue)
            query = query.Where(o => o.TerminalId == request.TerminalId.Value);

        if (!string.IsNullOrWhiteSpace(request.CashierId))
            query = query.Where(o => o.CashierId == request.CashierId);

        if (!string.IsNullOrWhiteSpace(request.PaymentMethod))
            query = query.Where(o => o.Payments.Any(p => p.PaymentMethod == request.PaymentMethod));

        var allMatchingOrders = await query.ToListAsync(cancellationToken);

        var paidOrders = allMatchingOrders
            .Where(o => o.PaymentStatus == "PAID" && o.OrderStatus != "VOIDED")
            .ToList();

        var voidedOrders = allMatchingOrders
            .Where(o => o.PaymentStatus == "VOIDED" || o.OrderStatus == "VOIDED")
            .ToList();

        var branchesById = await context.Branches.AsNoTracking()
            .ToDictionaryAsync(b => b.BranchId, cancellationToken);
        var outletsById = await context.Outlets.AsNoTracking()
            .ToDictionaryAsync(o => o.OutletId, cancellationToken);
        var terminalsById = await context.Terminals.AsNoTracking()
            .ToDictionaryAsync(t => t.TerminalId, cancellationToken);
        var paymentMethodsByCode = (await context.PaymentMethods.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(pm => pm.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var paidOrderIds = paidOrders.Select(o => o.OrderId).ToList();
        var returnRefunds = paidOrderIds.Count > 0
            ? await context.Refunds.AsNoTracking()
                .Include(r => r.OriginalPayment)
                .Where(r => r.VoidId == null && r.Status == "COMPLETED" && r.OriginalPayment != null && paidOrderIds.Contains(r.OriginalPayment.OrderId))
                .ToListAsync(cancellationToken)
            : new List<Refund>();

        int returnTxCount = paidOrderIds.Count > 0
            ? await context.SalesReturns.AsNoTracking()
                .CountAsync(sr => paidOrderIds.Contains(sr.OriginalOrderId) && sr.Status == "COMPLETED", cancellationToken)
            : 0;

        var refundByOrderId = returnRefunds
            .Where(r => r.OriginalPayment != null)
            .GroupBy(r => r.OriginalPayment!.OrderId)
            .ToDictionary(g => g.Key, g => Math.Round(g.Sum(r => r.RefundAmount), 2, MidpointRounding.AwayFromZero));

        decimal totalRefunds = Math.Round(returnRefunds.Sum(r => r.RefundAmount), 2, MidpointRounding.AwayFromZero);

        var validPayments = paidOrders
            .SelectMany(o => o.Payments)
            .Where(p => p.PaymentStatus == POS.Shared.Constants.PaymentStatuses.Paid
                && (string.IsNullOrWhiteSpace(request.PaymentMethod)
                    || string.Equals(p.PaymentMethod, request.PaymentMethod, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        decimal cashGross = validPayments
            .Where(p => string.Equals(p.PaymentMethod, "CASH", StringComparison.OrdinalIgnoreCase))
            .Sum(p => p.Amount);
        decimal cashRefunds = returnRefunds
            .Where(r => string.Equals(r.RefundMethod, "CASH", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.RefundAmount);

        decimal nonCashGross = validPayments
            .Where(p => !string.Equals(p.PaymentMethod, "CASH", StringComparison.OrdinalIgnoreCase))
            .Sum(p => p.Amount);
        decimal nonCashRefunds = returnRefunds
            .Where(r => !string.Equals(r.RefundMethod, "CASH", StringComparison.OrdinalIgnoreCase))
            .Sum(r => r.RefundAmount);

        var response = new SalesReportResponseDto
        {
            GeneratedAt = DateTime.UtcNow,
            Parameters = request,
            CompletedTransactionsCount = paidOrders.Count,
            VoidedTransactionsCount = voidedOrders.Count,
            VoidedAmount = Math.Round(voidedOrders.Sum(o => o.TotalAmount), 2, MidpointRounding.AwayFromZero),
            ReturnTransactionsCount = returnTxCount,
            GrossSales = Math.Round(paidOrders.Sum(o => o.Subtotal), 2, MidpointRounding.AwayFromZero),
            TotalDiscounts = Math.Round(paidOrders.Sum(o => o.DiscountAmount), 2, MidpointRounding.AwayFromZero),
            TotalRefunds = totalRefunds,
            NetSales = Math.Round(paidOrders.Sum(o => o.TotalAmount), 2, MidpointRounding.AwayFromZero),
            VatableSales = Math.Round(paidOrders.Sum(o => o.VatableSales), 2, MidpointRounding.AwayFromZero),
            VatExemptSales = Math.Round(paidOrders.Sum(o => o.VatExemptSales), 2, MidpointRounding.AwayFromZero),
            ZeroRatedSales = Math.Round(paidOrders.Sum(o => o.ZeroRatedSales), 2, MidpointRounding.AwayFromZero),
            OutputVat = Math.Round(paidOrders.Sum(o => o.VatAmount), 2, MidpointRounding.AwayFromZero),
            TotalPaymentsCollected = Math.Round(validPayments.Sum(p => p.Amount), 2, MidpointRounding.AwayFromZero),
            CashSalesCollected = Math.Round(cashGross - cashRefunds, 2, MidpointRounding.AwayFromZero),
            NonCashSalesCollected = Math.Round(nonCashGross - nonCashRefunds, 2, MidpointRounding.AwayFromZero)
        };

        response.AverageTransactionValue = response.CompletedTransactionsCount > 0
            ? Math.Round(response.NetSales / response.CompletedTransactionsCount, 2, MidpointRounding.AwayFromZero)
            : 0m;

        (int BranchId, string BranchName, int OutletId, string OutletName, int TerminalId, string TerminalCode, string TerminalName, bool IsLegacy) ResolveAttribution(Order o)
        {
            if (o.TerminalId > 0 && terminalsById.TryGetValue(o.TerminalId, out var term))
            {
                int outId = term.OutletId > 0 ? term.OutletId : o.OutletId;
                string outName = outletsById.TryGetValue(outId, out var outl)
                    ? outl.Name
                    : (outId > 0 ? $"Outlet #{outId}" : "Unknown / Legacy Outlet");
                int brId = o.BranchId > 0 ? o.BranchId : term.BranchId;
                string brName = branchesById.TryGetValue(brId, out var br)
                    ? br.Name
                    : (brId > 0 ? $"Branch #{brId}" : "Unknown Branch");
                return (brId, brName, outId, outName, term.TerminalId, term.TerminalCode, term.Name, false);
            }
            else
            {
                int outId = o.OutletId;
                string outName = outletsById.TryGetValue(outId, out var outl)
                    ? outl.Name
                    : (outId > 0 ? $"Outlet #{outId}" : "Unknown / Legacy Outlet");
                int brId = o.BranchId;
                string brName = branchesById.TryGetValue(brId, out var br)
                    ? br.Name
                    : (brId > 0 ? $"Branch #{brId}" : "Unknown Branch");
                string tCode = o.TerminalId > 0 ? $"LEGACY-{o.TerminalId}" : "LEGACY";
                string tName = o.TerminalId > 0 ? $"Unknown / Legacy Terminal (#{o.TerminalId})" : "Unknown / Legacy Terminal";
                return (brId, brName, outId, outName, o.TerminalId, tCode, tName, true);
            }
        }

        // Build Payment Method Breakdown (without multiplying order rows)
        var paymentCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in validPayments)
        {
            if (!string.IsNullOrWhiteSpace(p.PaymentMethod))
                paymentCodes.Add(p.PaymentMethod.Trim().ToUpperInvariant());
        }
        foreach (var r in returnRefunds)
        {
            if (!string.IsNullOrWhiteSpace(r.RefundMethod)
                && (string.IsNullOrWhiteSpace(request.PaymentMethod)
                    || string.Equals(r.RefundMethod, request.PaymentMethod, StringComparison.OrdinalIgnoreCase)))
            {
                paymentCodes.Add(r.RefundMethod.Trim().ToUpperInvariant());
            }
        }

        response.PaymentBreakdown = paymentCodes
            .Select(code =>
            {
                paymentMethodsByCode.TryGetValue(code, out var pm);
                var matchingPayments = validPayments
                    .Where(p => string.Equals(p.PaymentMethod?.Trim(), code, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var matchingRefunds = returnRefunds
                    .Where(r => string.Equals(r.RefundMethod?.Trim(), code, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                bool isCash = string.Equals(code, "CASH", StringComparison.OrdinalIgnoreCase);
                return new SalesReportPaymentBreakdownDto
                {
                    PaymentMethodCode = pm?.Code ?? code,
                    PaymentMethodName = isCash ? "Cash" : (pm?.Name ?? code),
                    IsCash = isCash,
                    PaymentCount = matchingPayments.Count,
                    GrossCollected = Math.Round(matchingPayments.Sum(p => p.Amount), 2, MidpointRounding.AwayFromZero),
                    RefundedAmount = Math.Round(matchingRefunds.Sum(r => r.RefundAmount), 2, MidpointRounding.AwayFromZero)
                };
            })
            .OrderBy(p => p.IsCash ? 0 : 1)
            .ThenByDescending(p => p.NetCollected)
            .ToList();

        // Build Terminal Breakdown (including any voided or legacy-terminal orders)
        response.TerminalBreakdown = allMatchingOrders
            .Select(o => new { Order = o, Attr = ResolveAttribution(o) })
            .GroupBy(x => (x.Attr.BranchId, x.Attr.OutletId, x.Attr.TerminalId))
            .Select(g =>
            {
                var firstAttr = g.First().Attr;
                var groupPaid = g.Where(x => x.Order.PaymentStatus == "PAID" && x.Order.OrderStatus != "VOIDED").Select(x => x.Order).ToList();
                var groupVoided = g.Where(x => x.Order.PaymentStatus == "VOIDED" || x.Order.OrderStatus == "VOIDED").Select(x => x.Order).ToList();
                decimal groupRefunds = groupPaid.Sum(o => refundByOrderId.GetValueOrDefault(o.OrderId, 0m));
                return new SalesReportTerminalBreakdownDto
                {
                    BranchId = firstAttr.BranchId,
                    BranchName = firstAttr.BranchName,
                    OutletId = firstAttr.OutletId,
                    OutletName = firstAttr.OutletName,
                    TerminalId = firstAttr.TerminalId,
                    TerminalCode = firstAttr.TerminalCode,
                    TerminalName = firstAttr.TerminalName,
                    IsLegacyUnknownTerminal = firstAttr.IsLegacy,
                    TransactionCount = groupPaid.Count,
                    VoidedCount = groupVoided.Count,
                    GrossSales = Math.Round(groupPaid.Sum(o => o.Subtotal), 2, MidpointRounding.AwayFromZero),
                    TotalDiscounts = Math.Round(groupPaid.Sum(o => o.DiscountAmount), 2, MidpointRounding.AwayFromZero),
                    TotalRefunds = Math.Round(groupRefunds, 2, MidpointRounding.AwayFromZero),
                    NetSales = Math.Round(groupPaid.Sum(o => o.TotalAmount), 2, MidpointRounding.AwayFromZero),
                    OutputVat = Math.Round(groupPaid.Sum(o => o.VatAmount), 2, MidpointRounding.AwayFromZero)
                };
            })
            .OrderBy(t => t.BranchName)
            .ThenBy(t => t.OutletName)
            .ThenBy(t => t.IsLegacyUnknownTerminal ? 1 : 0)
            .ThenBy(t => t.TerminalName)
            .ToList();

        string grouping = (request.Grouping ?? "DAILY").ToUpperInvariant();

        response.Breakdown = grouping switch
        {
            "WEEKLY" => paidOrders
                .GroupBy(o =>
                {
                    // ISO week-year, not calendar year: Dec 29-31 can be week 1 of the next year, Jan 1-3 week 53 of the previous.
                    var businessDay = BusinessDayClock.GetBusinessDate(o.CreatedAt).ToDateTime(TimeOnly.MinValue);
                    return $"{System.Globalization.ISOWeek.GetYear(businessDay):D4}-W{System.Globalization.ISOWeek.GetWeekOfYear(businessDay):D2}";
                })
                .Select(g => new SalesReportGroupItemDto
                {
                    Key = g.Key,
                    Label = g.Key,
                    TransactionCount = g.Count(),
                    GrossSales = g.Sum(o => o.Subtotal),
                    TotalDiscounts = g.Sum(o => o.DiscountAmount),
                    TotalRefunds = g.Sum(o => refundByOrderId.GetValueOrDefault(o.OrderId, 0m)),
                    NetSales = g.Sum(o => o.TotalAmount),
                    OutputVat = g.Sum(o => o.VatAmount)
                }).OrderBy(x => x.Key).ToList(),

            "MONTHLY" => paidOrders
                .GroupBy(o => BusinessDayClock.GetBusinessDate(o.CreatedAt).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture))
                .Select(g => new SalesReportGroupItemDto
                {
                    Key = g.Key,
                    Label = DateTime.Parse(g.Key + "-01").ToString("MMMM yyyy"),
                    TransactionCount = g.Count(),
                    GrossSales = g.Sum(o => o.Subtotal),
                    TotalDiscounts = g.Sum(o => o.DiscountAmount),
                    TotalRefunds = g.Sum(o => refundByOrderId.GetValueOrDefault(o.OrderId, 0m)),
                    NetSales = g.Sum(o => o.TotalAmount),
                    OutputVat = g.Sum(o => o.VatAmount)
                }).OrderBy(x => x.Key).ToList(),

            "YEARLY" => paidOrders
                .GroupBy(o => BusinessDayClock.GetBusinessDate(o.CreatedAt).ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture))
                .Select(g => new SalesReportGroupItemDto
                {
                    Key = g.Key,
                    Label = "Year " + g.Key,
                    TransactionCount = g.Count(),
                    GrossSales = g.Sum(o => o.Subtotal),
                    TotalDiscounts = g.Sum(o => o.DiscountAmount),
                    TotalRefunds = g.Sum(o => refundByOrderId.GetValueOrDefault(o.OrderId, 0m)),
                    NetSales = g.Sum(o => o.TotalAmount),
                    OutputVat = g.Sum(o => o.VatAmount)
                }).OrderBy(x => x.Key).ToList(),

            "CASHIER" => paidOrders
                .GroupBy(o => o.CashierId)
                .Select(g => new SalesReportGroupItemDto
                {
                    Key = g.Key,
                    Label = "Cashier: " + g.Key,
                    TransactionCount = g.Count(),
                    GrossSales = g.Sum(o => o.Subtotal),
                    TotalDiscounts = g.Sum(o => o.DiscountAmount),
                    TotalRefunds = g.Sum(o => refundByOrderId.GetValueOrDefault(o.OrderId, 0m)),
                    NetSales = g.Sum(o => o.TotalAmount),
                    OutputVat = g.Sum(o => o.VatAmount)
                }).OrderByDescending(x => x.NetSales).ToList(),

            "BRANCH" => paidOrders
                .Select(o => new { Order = o, Attr = ResolveAttribution(o) })
                .GroupBy(x => x.Attr.BranchId)
                .Select(g =>
                {
                    var attr = g.First().Attr;
                    return new SalesReportGroupItemDto
                    {
                        Key = g.Key.ToString(),
                        Label = $"{attr.BranchName} (Branch #{g.Key})",
                        BranchId = attr.BranchId,
                        BranchName = attr.BranchName,
                        TransactionCount = g.Count(),
                        GrossSales = g.Sum(x => x.Order.Subtotal),
                        TotalDiscounts = g.Sum(x => x.Order.DiscountAmount),
                        TotalRefunds = g.Sum(x => refundByOrderId.GetValueOrDefault(x.Order.OrderId, 0m)),
                        NetSales = g.Sum(x => x.Order.TotalAmount),
                        OutputVat = g.Sum(x => x.Order.VatAmount)
                    };
                }).OrderByDescending(x => x.NetSales).ToList(),

            "OUTLET" => paidOrders
                .Select(o => new { Order = o, Attr = ResolveAttribution(o) })
                .GroupBy(x => (x.Attr.BranchId, x.Attr.OutletId))
                .Select(g =>
                {
                    var attr = g.First().Attr;
                    return new SalesReportGroupItemDto
                    {
                        Key = $"{attr.BranchId}:{attr.OutletId}",
                        Label = $"{attr.BranchName} → {attr.OutletName}",
                        BranchId = attr.BranchId,
                        BranchName = attr.BranchName,
                        OutletId = attr.OutletId,
                        OutletName = attr.OutletName,
                        TransactionCount = g.Count(),
                        GrossSales = g.Sum(x => x.Order.Subtotal),
                        TotalDiscounts = g.Sum(x => x.Order.DiscountAmount),
                        TotalRefunds = g.Sum(x => refundByOrderId.GetValueOrDefault(x.Order.OrderId, 0m)),
                        NetSales = g.Sum(x => x.Order.TotalAmount),
                        OutputVat = g.Sum(x => x.Order.VatAmount)
                    };
                }).OrderByDescending(x => x.NetSales).ToList(),

            "TERMINAL" => paidOrders
                .Select(o => new { Order = o, Attr = ResolveAttribution(o) })
                .GroupBy(x => (x.Attr.BranchId, x.Attr.OutletId, x.Attr.TerminalId))
                .Select(g =>
                {
                    var attr = g.First().Attr;
                    return new SalesReportGroupItemDto
                    {
                        Key = $"{attr.BranchId}:{attr.OutletId}:{attr.TerminalId}",
                        Label = $"{attr.BranchName} → {attr.OutletName} → {attr.TerminalName} ({attr.TerminalCode})",
                        BranchId = attr.BranchId,
                        BranchName = attr.BranchName,
                        OutletId = attr.OutletId,
                        OutletName = attr.OutletName,
                        TerminalId = attr.TerminalId,
                        TerminalCode = attr.TerminalCode,
                        TerminalName = attr.TerminalName,
                        TransactionCount = g.Count(),
                        GrossSales = g.Sum(x => x.Order.Subtotal),
                        TotalDiscounts = g.Sum(x => x.Order.DiscountAmount),
                        TotalRefunds = g.Sum(x => refundByOrderId.GetValueOrDefault(x.Order.OrderId, 0m)),
                        NetSales = g.Sum(x => x.Order.TotalAmount),
                        OutputVat = g.Sum(x => x.Order.VatAmount)
                    };
                }).OrderByDescending(x => x.NetSales).ToList(),

            "PAYMENT" => response.PaymentBreakdown
                .Select(p => new SalesReportGroupItemDto
                {
                    Key = p.PaymentMethodCode,
                    Label = $"Payment Method: {p.PaymentMethodName} ({p.PaymentMethodCode})",
                    TransactionCount = p.PaymentCount,
                    GrossSales = p.GrossCollected,
                    TotalDiscounts = 0m,
                    TotalRefunds = p.RefundedAmount,
                    NetSales = p.GrossCollected,
                    OutputVat = 0m
                }).ToList(),

            _ => paidOrders
                .GroupBy(o => POS.Shared.Services.BusinessDayClock.GetBusinessDateString(o.CreatedAt))
                .Select(g => new SalesReportGroupItemDto
                {
                    Key = g.Key,
                    Label = g.Key,
                    TransactionCount = g.Count(),
                    GrossSales = g.Sum(o => o.Subtotal),
                    TotalDiscounts = g.Sum(o => o.DiscountAmount),
                    TotalRefunds = g.Sum(o => refundByOrderId.GetValueOrDefault(o.OrderId, 0m)),
                    NetSales = g.Sum(o => o.TotalAmount),
                    OutputVat = g.Sum(o => o.VatAmount)
                }).OrderBy(x => x.Key).ToList()
        };

        // Top selling products per category
        var productsWithCat = await context.Products.AsNoTracking()
            .Include(p => p.Category)
            .ToDictionaryAsync(p => p.ProductId, cancellationToken);

        var itemsGrouped = paidOrders.SelectMany(o => o.OrderItems)
            .GroupBy(i => i.ProductId)
            .Select(g =>
            {
                var first = g.First();
                productsWithCat.TryGetValue(first.ProductId, out var prod);
                var catId = prod?.CategoryId ?? 0;
                var catName = prod?.Category?.Name ?? "Uncategorized";
                var catColor = prod?.Category?.ColorHex;
                return new
                {
                    CategoryId = catId,
                    CategoryName = catName,
                    CategoryColorHex = catColor,
                    ProductId = first.ProductId,
                    ProductName = first.ProductName,
                    ProductShortCode = first.ProductShortCode,
                    QuantitySold = g.Sum(x => x.Quantity),
                    TotalRevenue = g.Sum(x => x.LineTotal),
                    OrderCount = g.Count()
                };
            })
            .ToList();

        response.CategoryTopProducts = itemsGrouped
            .GroupBy(x => (x.CategoryId, x.CategoryName, x.CategoryColorHex))
            .Select(cg => new CategoryTopProductDto
            {
                CategoryId = cg.Key.CategoryId,
                CategoryName = cg.Key.CategoryName,
                CategoryColorHex = cg.Key.CategoryColorHex,
                TopProducts = cg.OrderByDescending(p => p.QuantitySold)
                    .ThenByDescending(p => p.TotalRevenue)
                    .Take(5)
                    .Select(p => new TopProductItemDto
                    {
                        ProductId = p.ProductId,
                        ProductName = p.ProductName,
                        ProductShortCode = p.ProductShortCode,
                        QuantitySold = p.QuantitySold,
                        TotalRevenue = Math.Round(p.TotalRevenue, 2, MidpointRounding.AwayFromZero),
                        OrderCount = p.OrderCount
                    })
                    .ToList()
            })
            .OrderBy(c => c.CategoryName)
            .ToList();

        return response;
    }

    // A picked date (Unspecified) is already a Manila date; a UTC or server-local instant is converted to Manila first.
    private static DateOnly ManilaDate(DateTime value) =>
        DateOnly.FromDateTime(BusinessDayClock.ToManilaTime(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value));

    public async Task<DashboardSalesSummaryDto> GetDashboardSummaryAsync(int? branchId = null, CancellationToken cancellationToken = default)
    {
        // Orders.CreatedAt is Asia/Manila wall-clock time: bound it by Manila business days (04:00 cutoff, as in Z-Reading), never by UTC instants.
        var today = BusinessDayClock.GetBusinessDate(BusinessDayClock.UtcNow());
        var windowStart = BusinessDayClock.GetPeriodLocal(new DateOnly(today.Year - 4, 1, 1)).StartLocal;
        var windowEnd = BusinessDayClock.GetPeriodLocal(today).EndLocal; // exclusive

        var paidOrders = context.Orders.AsNoTracking()
            .Where(o => o.OrderStatus != "CANCELLED" && o.PaymentStatus == "PAID" && o.OrderStatus != "VOIDED");
        if (branchId.HasValue)
            paidOrders = paidOrders.Where(o => o.BranchId == branchId.Value);

        // One SUM/COUNT per business day (at most ~1,830 rows). Every card and trend below is rolled up from this single result,
        // so each period's amount and order count use identical bounds and the same snapshot.
        var days = (await paidOrders
                .Where(o => o.CreatedAt >= windowStart && o.CreatedAt < windowEnd)
                .GroupBy(o => o.CreatedAt.AddHours(-BusinessDayClock.BusinessDayCutoffTimeOfDay.TotalHours).Date)
                .Select(g => new { Day = g.Key, Count = g.Count(), Gross = g.Sum(o => o.Subtotal), Net = g.Sum(o => o.TotalAmount) })
                .ToListAsync(cancellationToken))
            .Select(d => new DayTotal(DateOnly.FromDateTime(d.Day), d.Count, d.Gross, d.Net))
            .ToList();

        var todayTotal = Total(days.Where(d => d.Date == today));
        var monthTotal = Total(days.Where(d => d.Date.Year == today.Year && d.Date.Month == today.Month));
        var yearTotal = Total(days.Where(d => d.Date.Year == today.Year));

        var productsCount = await context.Products.CountAsync(p => !p.IsDeleted && p.IsActive, cancellationToken);
        var categoriesCount = await context.Categories.CountAsync(c => !c.IsDeleted && c.IsActive, cancellationToken);

        // Daily Trend (last 7 business days), Monthly Trend (current year), Yearly Trend (past 5 years) - all Asia/Manila business dates.
        var dailyTrend = days
            .Where(d => d.Date >= today.AddDays(-6))
            .Select(d => TrendItem(d.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), d.Date.ToDateTime(TimeOnly.MinValue).ToString("ddd, MMM dd"), [d]))
            .OrderBy(x => x.Key)
            .ToList();
        var monthlyTrend = days
            .Where(d => d.Date.Year == today.Year)
            .GroupBy(d => d.Date.Month)
            .Select(g => TrendItem($"{today.Year:D4}-{g.Key:D2}", new DateTime(today.Year, g.Key, 1).ToString("MMM yyyy"), g))
            .OrderBy(x => x.Key)
            .ToList();
        var yearlyTrend = days
            .GroupBy(d => d.Date.Year)
            .Select(g => TrendItem(g.Key.ToString("D4"), g.Key.ToString("D4"), g))
            .OrderBy(x => x.Key)
            .ToList();

        // Top selling products per category (all paid orders), aggregated in the database.
        var productSales = await context.OrderItems.AsNoTracking()
            .Where(i => paidOrders.Any(o => o.OrderId == i.OrderId))
            .GroupBy(i => i.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                ProductName = g.Max(i => i.ProductName),
                ProductShortCode = g.Max(i => i.ProductShortCode),
                QuantitySold = g.Sum(i => i.Quantity),
                TotalRevenue = g.Sum(i => i.LineTotal),
                OrderCount = g.Count()
            })
            .ToListAsync(cancellationToken);

        var productsWithCat = await context.Products.AsNoTracking()
            .Include(p => p.Category)
            .ToDictionaryAsync(p => p.ProductId, cancellationToken);

        var topPerCat = productSales
            .Select(p =>
            {
                productsWithCat.TryGetValue(p.ProductId, out var prod);
                return new
                {
                    CategoryId = prod?.CategoryId ?? 0,
                    CategoryName = prod?.Category?.Name ?? "Uncategorized",
                    CategoryColorHex = prod?.Category?.ColorHex,
                    Product = p
                };
            })
            .GroupBy(x => (x.CategoryId, x.CategoryName, x.CategoryColorHex))
            .Select(cg => new CategoryTopProductDto
            {
                CategoryId = cg.Key.CategoryId,
                CategoryName = cg.Key.CategoryName,
                CategoryColorHex = cg.Key.CategoryColorHex,
                TopProducts = cg.OrderByDescending(x => x.Product.QuantitySold)
                    .ThenByDescending(x => x.Product.TotalRevenue)
                    .Take(5)
                    .Select(x => new TopProductItemDto
                    {
                        ProductId = x.Product.ProductId,
                        ProductName = x.Product.ProductName,
                        ProductShortCode = x.Product.ProductShortCode,
                        QuantitySold = x.Product.QuantitySold,
                        TotalRevenue = Math.Round(x.Product.TotalRevenue, 2, MidpointRounding.AwayFromZero),
                        OrderCount = x.Product.OrderCount
                    })
                    .ToList()
            })
            .OrderBy(c => c.CategoryName)
            .ToList();

        return new DashboardSalesSummaryDto
        {
            TodaySales = Round(todayTotal.Net),
            TodayOrdersCount = todayTotal.Count,
            TodayAverageOrderValue = Average(todayTotal),
            ThisMonthSales = Round(monthTotal.Net),
            ThisMonthOrdersCount = monthTotal.Count,
            ThisMonthAverageOrderValue = Average(monthTotal),
            ThisYearSales = Round(yearTotal.Net),
            ThisYearOrdersCount = yearTotal.Count,
            ThisYearAverageOrderValue = Average(yearTotal),
            ActiveProductsCount = productsCount,
            ActiveCategoriesCount = categoriesCount,
            DailySalesTrend = dailyTrend,
            MonthlySalesTrend = monthlyTrend,
            YearlySalesTrend = yearlyTrend,
            TopSellingProductsPerCategory = topPerCat
        };
    }

    private sealed record DayTotal(DateOnly Date, int Count, decimal Gross, decimal Net);

    private static DayTotal Total(IEnumerable<DayTotal> days) =>
        days.Aggregate(new DayTotal(default, 0, 0m, 0m), (a, d) => new DayTotal(default, a.Count + d.Count, a.Gross + d.Gross, a.Net + d.Net));

    // Average ticket = paid sales / paid orders over the same period; 0 when the period has no paid orders.
    private static decimal Average(DayTotal t) => t.Count > 0 ? Round(t.Net / t.Count) : 0m;

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static SalesReportGroupItemDto TrendItem(string key, string label, IEnumerable<DayTotal> days)
    {
        var t = Total(days);
        return new SalesReportGroupItemDto { Key = key, Label = label, TransactionCount = t.Count, GrossSales = Round(t.Gross), NetSales = Round(t.Net) };
    }
}
