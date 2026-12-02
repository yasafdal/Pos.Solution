using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using POS.Api.Controllers;
using POS.Api.Models;
using POS.Client.Data;
using POS.Client.Services;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Tests;

/// <summary>Partial payment / downpayment (advance order) scenarios.</summary>
public static partial class Program
{
    private static async Task RunAdvanceOrderTestsAsync()
    {
        await RunTestAsync("AO-01 Ledger rules (zero/negative/over-balance, 2k+3k+5k, release, status)", TestAdvanceOrder01_LedgerRules);
        await RunTestAsync("AO-02 Server: create, collect, idempotent replay, over-collection 409, reports", TestAdvanceOrder02_ServerCollectAndReports);
        await RunTestAsync("AO-03 Server: refund needs supervisor, cancel needs zero balance, append-only ledger", TestAdvanceOrder03_RefundCancelAudit);
        await RunTestAsync("AO-04 End-to-end offline: 5k down + 5k pickup → one sale, synced once", TestAdvanceOrder04_OfflineEndToEnd);
    }

    private static async Task TestAdvanceOrder01_LedgerRules()
    {
        Assert(AdvanceOrderLedger.ValidateCollection(0m, 10000m, 0m) != null, "Zero downpayment must be rejected.");
        Assert(AdvanceOrderLedger.ValidateCollection(-1m, 10000m, 0m) != null, "Negative downpayment must be rejected.");
        Assert(AdvanceOrderLedger.ValidateCollection(10000.01m, 10000m, 0m) != null, "Downpayment above total must be rejected.");
        Assert(AdvanceOrderLedger.ValidateCollection(1.005m, 10000m, 0m) != null, "More than 2 decimals must be rejected.");
        Assert(AdvanceOrderLedger.ValidateCollection(5000m, 10000m, 0m) == null, "5k downpayment on 10k must be valid.");
        Assert(AdvanceOrderLedger.ValidateCollection(5000.01m, 10000m, 5000m) != null, "Over-collecting the balance must be rejected.");
        Assert(AdvanceOrderLedger.ValidateCollection(1m, 10000m, 10000m) != null, "Collecting on a fully paid order must be rejected.");

        var ledger = new List<AdvanceOrderPaymentDto>();
        decimal[] steps = { 2000m, 3000m, 5000m };
        string[] expected = { PaymentStatuses.PartiallyPaid, PaymentStatuses.PartiallyPaid, PaymentStatuses.Paid };
        for (int i = 0; i < steps.Length; i++)
        {
            Assert(AdvanceOrderLedger.ValidateCollection(steps[i], 10000m, AdvanceOrderLedger.NetPaid(ledger)) == null, $"Step {i} must be valid.");
            ledger.Add(new AdvanceOrderPaymentDto { PaymentId = $"p{i}", Kind = AdvanceOrderPaymentKinds.Payment, Amount = steps[i] });
            Assert(AdvanceOrderLedger.PaymentStatusFor(10000m, ledger) == expected[i], $"Step {i} status must be {expected[i]}.");
        }
        Assert(AdvanceOrderLedger.Balance(10000m, AdvanceOrderLedger.NetPaid(ledger)) == 0m, "Balance must be zero after 2k+3k+5k.");

        Assert(AdvanceOrderLedger.ValidateRelease(FulfillmentStatuses.ReadyForPickup, 10000m, 5000m, 10000m, 5000m, 0m) != null, "Release with balance must fail.");
        Assert(AdvanceOrderLedger.ValidateRelease(FulfillmentStatuses.ReadyForPickup, 10000m, 10000m, 10000m, 10000m, 0m) == null, "Release when fully paid must succeed.");
        Assert(AdvanceOrderLedger.ValidateRelease(FulfillmentStatuses.Fulfilled, 10000m, 10000m, 10000m, 10000m, 0m) != null, "Second release must fail.");
        Assert(AdvanceOrderLedger.ValidateRelease(FulfillmentStatuses.ReadyForPickup, 10000m, 10000m, 10500m, 10000m, 500m) != null, "Changed total must fail.");
        Assert(AdvanceOrderLedger.ValidateRelease(FulfillmentStatuses.ReadyForPickup, 10000m, 10000m, 10000m, 9000m, 1000m) != null, "Extra tender must fail.");

        Assert(AdvanceOrderLedger.ValidateStatusChange(FulfillmentStatuses.PendingFulfillment, FulfillmentStatuses.Fulfilled, 10000m) != null, "FULFILLED only via checkout.");
        Assert(AdvanceOrderLedger.ValidateStatusChange(FulfillmentStatuses.PendingFulfillment, FulfillmentStatuses.Cancelled, 1m) != null, "Cancel with paid money must fail.");
        Assert(AdvanceOrderLedger.ValidateStatusChange(FulfillmentStatuses.PendingFulfillment, FulfillmentStatuses.Cancelled, 0m) == null, "Cancel with zero net paid must succeed.");
        Assert(AdvanceOrderLedger.ValidateStatusChange(FulfillmentStatuses.Cancelled, FulfillmentStatuses.Processing, 0m) != null, "Terminal states never change.");

        // An entry the server rejected (CONFLICT) stays in history but never counts toward the balance.
        var localOrder = new LocalAdvanceOrder { AdvanceOrderId = "ao", TotalAmount = 10000m };
        var dto = AdvanceOrderService.ToDto(localOrder, new[]
        {
            new LocalAdvanceOrderPayment { PaymentId = "a", AdvanceOrderId = "ao", Amount = 5000m, SyncStatus = "SYNCED" },
            new LocalAdvanceOrderPayment { PaymentId = "b", AdvanceOrderId = "ao", Amount = 5000m, SyncStatus = AdvanceOrderConstants.ConflictSyncStatus }
        });
        Assert(dto.AmountPaid == 5000m && dto.Balance == 5000m && dto.Payments.Count == 2, $"Conflicted entry must not count (paid {dto.AmountPaid}).");
        return;
    }

    private static string AoCartJson(decimal price) => JsonSerializer.Serialize(new OrderCreateDto
    {
        BranchId = 1, OutletId = 1, TerminalId = 1, CashierId = "cashier1", OrderType = "TAKEOUT",
        Items = [new OrderItemCreateDto { ProductId = 1, ProductName = "Whole Lechon", Quantity = 1m, BasePrice = price, TaxName = "VATable" }]
    });

    private static AdvanceOrderPaymentDto AoPayment(string orderId, decimal amount, string method = "CASH", long? shiftId = 1) => new()
    {
        PaymentId = Guid.NewGuid().ToString(),
        AdvanceOrderId = orderId,
        Kind = AdvanceOrderPaymentKinds.Payment,
        Amount = amount,
        TenderedAmount = amount,
        PaymentMethod = method,
        ReferenceNumber = method == "CASH" ? null : "REF-1",
        PaidAt = BusinessDayClock.ManilaNow(),
        CashierId = "cashier1",
        TerminalId = 1,
        ShiftId = shiftId
    };

    private static async Task<(AdvanceOrdersController Ctrl, AdvanceOrderDto Created)> CreateServerAdvanceOrderAsync(PosDbContext db, decimal total, decimal down)
    {
        var ctrl = new AdvanceOrdersController(db);
        SetUserContext(ctrl, "cashier1", "Cashier", branchId: 1, terminalId: 1);
        string id = Guid.NewGuid().ToString();
        var result = await ctrl.Create(new AdvanceOrderDto
        {
            AdvanceOrderId = id,
            ReferenceNumber = "AO01-" + id[..6],
            BranchId = 1, OutletId = 1, TerminalId = 1, CashierId = "cashier1",
            CustomerName = "Juan Dela Cruz", CustomerPhone = "09170000000",
            TotalAmount = total,
            CreatedAt = BusinessDayClock.ManilaNow(),
            CartJson = AoCartJson(total),
            Payments = down > 0m ? [AoPayment(id, down)] : []
        });
        var created = (result.Result as OkObjectResult)?.Value as AdvanceOrderDto;
        Assert(created != null, $"Create must return OK (got {result.Result?.GetType().Name}: {(result.Result as ObjectResult)?.Value}).");
        return (ctrl, created!);
    }

    private static async Task TestAdvanceOrder02_ServerCollectAndReports()
    {
        var (conn, db, _) = await CreateTestEnvAsync();
        await using var cleanup = conn;
        var (ctrl, order) = await CreateServerAdvanceOrderAsync(db, 10000m, 5000m);
        Assert(order.PaymentStatus == PaymentStatuses.PartiallyPaid && order.Balance == 5000m, $"After 5k down: {order.PaymentStatus} balance {order.Balance}.");
        Assert(order.FulfillmentStatus == FulfillmentStatuses.PendingFulfillment, "New order must be PENDING_FULFILLMENT.");

        // Over-balance and invalid amounts are rejected server-side.
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, AoPayment(order.AdvanceOrderId, 5000.01m))).Result is ConflictObjectResult or BadRequestObjectResult, "Over-collection must be rejected.");
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, AoPayment(order.AdvanceOrderId, 0m))).Result is BadRequestObjectResult or ConflictObjectResult, "Zero payment must be rejected.");

        var final = AoPayment(order.AdvanceOrderId, 5000m, "GCASH");
        var paid = (await ctrl.AddPayment(order.AdvanceOrderId, final)).Result as OkObjectResult;
        var paidDto = paid?.Value as AdvanceOrderDto;
        Assert(paidDto?.PaymentStatus == PaymentStatuses.Paid && paidDto.Balance == 0m, "Collecting the balance must mark PAID.");

        // Retry of the same payment (timeout replay) must not duplicate.
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, final)).Result is OkObjectResult, "Payment replay must be idempotent.");
        // A second terminal trying to collect again must be refused.
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, AoPayment(order.AdvanceOrderId, 1m))).Result is ConflictObjectResult or BadRequestObjectResult, "Collecting on a paid order must be refused.");
        Assert(await db.AdvanceOrderPayments.CountAsync() == 2, "Exactly two payment rows must exist.");
        Assert(await db.AdvanceOrders.CountAsync() == 1, "Exactly one advance order must exist.");

        // Collection report: both payments, totals 10k; outstanding list empty.
        var from = BusinessDayClock.ManilaNow().AddDays(-1);
        var to = BusinessDayClock.ManilaNow().AddDays(1);
        var collections = ((await ctrl.Collections(from, to)).Result as OkObjectResult)?.Value as List<AdvanceOrderPaymentDto>;
        Assert(collections?.Count == 2 && collections.Sum(c => c.Amount) == 10000m, $"Collections must total 10,000 (got {collections?.Sum(c => c.Amount)}).");
        Assert(collections!.All(c => c.OrderReferenceNumber == order.ReferenceNumber && c.CashierId == "cashier1" && c.TerminalId == 1), "Collection rows need order no., cashier and terminal.");
        var outstanding = ((await ctrl.List(outstandingOnly: true)).Result as OkObjectResult)?.Value as List<AdvanceOrderDto>;
        Assert(outstanding?.Count == 0, "Outstanding report must be empty once paid.");
        Assert(await db.Orders.CountAsync() == 0, "Deposits must never create a sale.");

        // A DEPOSIT tender that is not tied to an advance order is rejected by the sale sync.
        var bogus = await CreateTerminalSyncController(db).SyncTransaction(new OfflineTransactionSyncRequest
        {
            LocalTransactionId = Guid.NewGuid().ToString(), DeviceIdentifier = "DEV", BranchId = 1, TerminalId = 1, CashierId = "cashier1",
            InvoiceNumber = "TXN1-9", TransactionDate = BusinessDayClock.ManilaNow(), ReferenceDataVersion = "1", IdempotencyKey = "k", PayloadHash = "h",
            TotalAmount = 10000m,
            Payments = [new OfflinePaymentDto { PaymentMethod = AdvanceOrderConstants.DepositPaymentMethod, Amount = 10000m }]
        });
        Assert(bogus.Result is ConflictObjectResult or BadRequestObjectResult, $"DEPOSIT without an advance order must be rejected (got {bogus.Result?.GetType().Name}).");
        Assert(await db.Orders.CountAsync() == 0, "Rejected DEPOSIT sale must not be saved.");

        // The online payment endpoint must not accept DEPOSIT either.
        db.Orders.Add(new Order
        {
            OrderId = 501, BranchId = 1, OutletId = 1, TerminalId = 1, ShiftId = 1, OrderNumber = "ORD-501", OrderType = "TAKEOUT", CashierId = "cashier1",
            OrderStatus = "PENDING", PaymentStatus = "UNPAID", Subtotal = 100m, TotalAmount = 100m, CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var payCtrl = new PaymentsController(db, new POS.Api.Services.SequenceService(db));
        SetUserContext(payCtrl, "cashier1", "Cashier", branchId: 1, terminalId: 1);
        var depositPay = await payCtrl.ProcessPayment(new PaymentProcessDto { OrderId = 501, PaymentMethod = "deposit", Amount = 100m, AmountTendered = 100m, ProcessedBy = "cashier1" });
        Assert(depositPay.Result is BadRequestObjectResult, $"POST /api/payments must reject DEPOSIT (got {depositPay.Result?.GetType().Name}).");

        // A cashier token without a branch claim may not list other branches' orders.
        var noBranch = new AdvanceOrdersController(db);
        SetUserContext(noBranch, "cashier1", "Cashier");
        Assert((await noBranch.List()).Result is ForbidResult, "Cashier without a branch claim must be forbidden from listing advance orders.");
        // A cashier cannot record a payment under someone else's name.
        var spoof = AoPayment(order.AdvanceOrderId, 1m);
        spoof.CashierId = "cashier2";
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, spoof)).Result is ForbidResult, "Recording a payment as another cashier must be forbidden.");
    }

    private static async Task TestAdvanceOrder03_RefundCancelAudit()
    {
        var (conn, db, _) = await CreateTestEnvAsync();
        await using var cleanup = conn;
        var (ctrl, order) = await CreateServerAdvanceOrderAsync(db, 8000m, 3000m);
        string downId = order.Payments.Single().PaymentId;

        AdvanceOrderPaymentDto Refund(decimal amount, string? pinHash) => new()
        {
            PaymentId = Guid.NewGuid().ToString(), AdvanceOrderId = order.AdvanceOrderId, Kind = AdvanceOrderPaymentKinds.Refund,
            RefundOfPaymentId = downId, Amount = amount, TenderedAmount = amount, PaymentMethod = "CASH", PaidAt = BusinessDayClock.ManilaNow(),
            CashierId = "cashier1", TerminalId = 1, ShiftId = 1, Reason = "Customer changed mind", SupervisorPinHash = pinHash
        };

        var cancelEarly = await ctrl.UpdateStatus(order.AdvanceOrderId, new AdvanceOrderStatusUpdateDto
        {
            AdvanceOrderId = order.AdvanceOrderId, FulfillmentStatus = FulfillmentStatuses.Cancelled, Reason = "x", ChangedBy = "cashier1",
            SupervisorPinHash = ComputeUpperSha256Hex("9999"), TerminalId = 1, ChangedAt = BusinessDayClock.ManilaNow()
        });
        Assert(cancelEarly.Result is ConflictObjectResult or BadRequestObjectResult, "Cancel with money still held must be refused.");

        var noSup = await ctrl.AddPayment(order.AdvanceOrderId, Refund(1000m, null));
        Assert(noSup.Result is ObjectResult { StatusCode: 403 } or ForbidResult or BadRequestObjectResult, $"Refund without supervisor must be refused (got {noSup.Result?.GetType().Name}).");
        var badSup = await ctrl.AddPayment(order.AdvanceOrderId, Refund(1000m, ComputeUpperSha256Hex("2222")));
        Assert(badSup.Result is not OkObjectResult, "A cashier PIN must not authorize a refund.");

        var partial = ((await ctrl.AddPayment(order.AdvanceOrderId, Refund(1000m, ComputeUpperSha256Hex("9999")))).Result as OkObjectResult)?.Value as AdvanceOrderDto;
        Assert(partial?.AmountPaid == 2000m && partial.PaymentStatus == PaymentStatuses.PartiallyPaid, $"Partial refund leaves 2,000 (got {partial?.AmountPaid}).");
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, Refund(2000.01m, ComputeUpperSha256Hex("9999")))).Result is not OkObjectResult, "Refund above refundable must be refused.");
        var full = ((await ctrl.AddPayment(order.AdvanceOrderId, Refund(2000m, ComputeUpperSha256Hex("9999")))).Result as OkObjectResult)?.Value as AdvanceOrderDto;
        Assert(full?.AmountPaid == 0m && full.PaymentStatus == PaymentStatuses.Refunded, "Full refund must mark REFUNDED.");

        var cancelled = ((await ctrl.UpdateStatus(order.AdvanceOrderId, new AdvanceOrderStatusUpdateDto
        {
            AdvanceOrderId = order.AdvanceOrderId, FulfillmentStatus = FulfillmentStatuses.Cancelled, Reason = "Customer cancelled", ChangedBy = "cashier1",
            SupervisorPinHash = ComputeUpperSha256Hex("9999"), TerminalId = 1, ChangedAt = BusinessDayClock.ManilaNow()
        })).Result as OkObjectResult)?.Value as AdvanceOrderDto;
        Assert(cancelled?.FulfillmentStatus == FulfillmentStatuses.Cancelled && cancelled.CancelledBy == "cashier1", "Cancel with supervisor must succeed.");
        Assert(await serverAuditApprovedAsync(), "Cancel audit must record the approving supervisor.");
        async Task<bool> serverAuditApprovedAsync() => await db.AdvanceOrderAuditLogs.AnyAsync(a => a.Action == "CANCELLED" && a.ApprovedBy == "manager1");
        Assert((await ctrl.AddPayment(order.AdvanceOrderId, AoPayment(order.AdvanceOrderId, 100m))).Result is not OkObjectResult, "Payments on a cancelled order must be refused.");

        Assert(await db.AdvanceOrderPayments.CountAsync() == 3, "Ledger keeps the payment plus both refunds.");
        var audit = await db.AdvanceOrderAuditLogs.Select(a => a.Action).ToListAsync();
        Assert(audit.Contains("CREATED") && audit.Count(a => a == "PAYMENT_REFUNDED") == 2 && audit.Any(a => a.Contains("CANCEL")), $"Audit trail incomplete: {string.Join(",", audit)}.");

        var row = await db.AdvanceOrderPayments.FirstAsync();
        row.Amount = 1m;
        bool blocked = false;
        try { await db.SaveChangesAsync(); } catch (InvalidOperationException) { blocked = true; }
        Assert(blocked, "Payment ledger rows must be append-only.");
    }

    private static async Task TestAdvanceOrder04_OfflineEndToEnd()
    {
        using var scope = new TempLocalDbScope("ao04");
        SetDeterministicManilaClock(DateTime.UtcNow);
        var (conn, serverDb, serverShift) = await CreateTestEnvAsync();
        await using var cleanup = conn;
        serverDb.Categories.Add(new Category { CategoryId = 1, Name = "Meals", IsActive = true });
        serverDb.Products.Add(new Product { ProductId = 1, CategoryId = 1, Name = "Lechon Meal", ProductType = "SIMPLE", Price = 224m, IsActive = true });
        serverDb.InvoiceSequences.Add(new InvoiceSequence
        {
            TerminalId = 1, SeriesCode = "TXN1", Prefix = "TXN1-", StartingNumber = 1, EndingNumber = 10000, LastIssuedNumber = 0, PaddingLength = 7, IsActive = true
        });
        await serverDb.SaveChangesAsync();

        await SeedOfflineBaselineAsync(configureOpeningFund: true, openingFund: 2000m, lastInvoiceNumber: 0);
        using (var db = new LocalPosDbContext())
        {
            db.CashDrawerShifts.Add(new LocalCashDrawerShift
            {
                ShiftId = serverShift.ShiftId, BranchId = 1, TerminalId = 1, CashierId = "cashier1",
                OpeningFloat = 2000m, ExpectedBalance = 2000m, OpeningConfirmed = true, Status = "OPEN", OpenedAt = serverShift.OpenedAt
            });
            await db.SaveChangesAsync();
        }

        var session = CreateOfflineTestSession(CreateSyntheticJwt("cashier1", "Cashier"), "cashier1", "Cashier");
        using var offlineHttp = new HttpClient(new InProcSyncHandler(_ => throw new HttpRequestException("Offline"))) { BaseAddress = new Uri("http://localhost/") };
        var service = new AdvanceOrderService(session, offlineHttp);

        // 1. Offline: take the order with a 5,000 cash downpayment.
        var cart = BuildSingleCashOrderDto(serverShift.ShiftId);
        cart.Items[0].BasePrice = 10000m;
        cart.Items[0].ProductName = "Whole Lechon";
        var bad = await service.CreateAsync(cart, 10000m, 0m, "CASH", 0m, null, "Juan", null, null, null);
        Assert(!bad.Success, "Zero downpayment must be refused.");
        bad = await service.CreateAsync(cart, 10000m, 10001m, "CASH", 10001m, null, "Juan", null, null, null);
        Assert(!bad.Success, "Downpayment above total must be refused.");
        var created = await service.CreateAsync(cart, 10000m, 5000m, "CASH", 5500m, null, "Juan Dela Cruz", "0917", DateTime.Today.AddDays(3), "Pickup 5pm");
        Assert(created.Success && created.Order!.Balance == 5000m && created.Order.PaymentStatus == PaymentStatuses.PartiallyPaid,
            $"Create failed: {created.Error}");
        var ao = created.Order!;
        Assert(ao.Payments.Single().ChangeAmount == 500m, "Cash change must be recorded on the downpayment.");

        // 2. Release is blocked while a balance remains.
        var (blockedSale, blockedError) = service.BuildReleaseSale(ao, serverShift.ShiftId, null);
        Assert(blockedSale == null && blockedError != null, "Release with balance must be refused.");
        Assert(!(await service.CollectAsync(ao.AdvanceOrderId, 5000.01m, "CASH", 6000m, null)).Success, "Over-collection must be refused.");

        // 3. Pickup: collect the balance (offline), then release as the single sale.
        var collected = await service.CollectAsync(ao.AdvanceOrderId, 5000m, "CASH", 5000m, null);
        Assert(collected.Success && collected.Order!.Balance == 0m && collected.Order.PaymentStatus == PaymentStatuses.Paid, $"Collect failed: {collected.Error}");
        var (sale, saleError) = service.BuildReleaseSale(collected.Order!, serverShift.ShiftId, null);
        Assert(sale != null, $"Release sale build failed: {saleError}");
        using (var checkoutDb = new LocalPosDbContext())
        {
            var checkout = new OfflineCheckoutService(checkoutDb, session);
            var released = await checkout.ProcessSaleAsync(sale!, 10000m, AdvanceOrderConstants.DepositPaymentMethod, ao.ReferenceNumber, "cashier1");
            Assert(released.Success, $"Release checkout failed: {released.ErrorMessage}");
            var again = await checkout.ProcessSaleAsync(service.BuildReleaseSale(collected.Order!, serverShift.ShiftId, null).Sale!, 10000m,
                AdvanceOrderConstants.DepositPaymentMethod, ao.ReferenceNumber, "cashier1");
            Assert(!again.Success, "A second release of the same order must be refused.");
            var plainDeposit = BuildSingleCashOrderDto(serverShift.ShiftId);
            plainDeposit.Splits = [new PaymentSplitDto { PaymentMethod = AdvanceOrderConstants.DepositPaymentMethod, Amount = 224m }];
            Assert(!(await checkout.ProcessSaleAsync(plainDeposit, 224m, AdvanceOrderConstants.DepositPaymentMethod, null, "cashier1")).Success,
                "DEPOSIT tender without an advance order must be refused.");
        }

        // Before the sale syncs, a refresh showing the server's older (open) copy must not reopen the released order.
        using (var staleHttp = new HttpClient(new InProcSyncHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new List<AdvanceOrderDto>
               {
                   new() { AdvanceOrderId = ao.AdvanceOrderId, ReferenceNumber = ao.ReferenceNumber, BranchId = 1, OutletId = 1, TerminalId = 1, CashierId = "cashier1",
                           TotalAmount = 10000m, FulfillmentStatus = FulfillmentStatuses.ReadyForPickup, CartJson = ao.CartJson, CreatedAt = ao.CreatedAt }
               }) }))) { BaseAddress = new Uri("http://localhost/") })
        {
            Assert(await new AdvanceOrderService(session, staleHttp).RefreshFromServerAsync() == null, "Refresh against the stub server must succeed.");
        }

        using (var db = new LocalPosDbContext())
        {
            var localAo = await db.AdvanceOrders.AsNoTracking().SingleAsync();
            Assert(localAo.FulfillmentStatus == FulfillmentStatuses.Fulfilled && localAo.SaleInvoiceNumber != null, "Local order must be FULFILLED with the sale invoice.");
            Assert(await db.Orders.CountAsync() == 1, "Exactly one local sale must exist.");
            var shift = await db.CashDrawerShifts.AsNoTracking().SingleAsync(s => s.ShiftId == serverShift.ShiftId);
            Assert(shift.TotalCashIn == 10000m && shift.TotalCashSales == 0m, $"Cash deposits are cash-in, not cash sales (in {shift.TotalCashIn}, sales {shift.TotalCashSales}).");
            var recon = await ShiftSession.BuildLocalPaymentReconciliationsAsync(db, shift);
            Assert(recon.All(r => r.PaymentMethodCode != AdvanceOrderConstants.DepositPaymentMethod), "DEPOSIT must never be a tender to declare.");
            Assert(recon.Single(r => r.IsCash).ExpectedAmount == 12000m, $"Expected drawer cash = float 2,000 + deposits 10,000 (got {recon.Single(r => r.IsCash).ExpectedAmount}).");
        }

        // 4. Reconnect: sync everything through the real controllers.
        var syncCtrl = CreateTerminalSyncController(serverDb);
        var aoCtrl = new AdvanceOrdersController(serverDb);
        SetUserContext(aoCtrl, "POS-1", "Terminal", branchId: 1, terminalId: 1);
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        int advanceCalls = 0;
        using var onlineHttp = new HttpClient(new InProcSyncHandler(async req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            string body = req.Content == null ? "" : await req.Content.ReadAsStringAsync();
            if (path.EndsWith("api/offline-sync/transactions", StringComparison.OrdinalIgnoreCase))
                return ActionResultToHttpResponse(await syncCtrl.SyncTransaction(JsonSerializer.Deserialize<OfflineTransactionSyncRequest>(body, jsonOpts)!));
            if (path.EndsWith("api/offline-sync/cash-movements", StringComparison.OrdinalIgnoreCase))
                return ActionResultToHttpResponse(await syncCtrl.SyncCashMovement(JsonSerializer.Deserialize<OfflineCashMovementSyncRequest>(body, jsonOpts)!));
            if (path.StartsWith("/api/advance-orders", StringComparison.OrdinalIgnoreCase))
            {
                advanceCalls++;
                var parts = path.Trim('/').Split('/');
                if (parts.Length == 2)
                    return ActionResultToHttpResponse(await aoCtrl.Create(JsonSerializer.Deserialize<AdvanceOrderDto>(body, jsonOpts)!));
                if (parts[3] == "payments")
                    return ActionResultToHttpResponse(await aoCtrl.AddPayment(parts[2], JsonSerializer.Deserialize<AdvanceOrderPaymentDto>(body, jsonOpts)!));
                return ActionResultToHttpResponse(await aoCtrl.UpdateStatus(parts[2], JsonSerializer.Deserialize<AdvanceOrderStatusUpdateDto>(body, jsonOpts)!));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })) { BaseAddress = new Uri("http://localhost/") };
        onlineHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);

        using (var syncDb = new LocalPosDbContext())
        {
            var syncSvc = new OfflineTransactionSyncService(syncDb);
            var queue = await syncSvc.GetPendingOutboxItemsAsync();
            int aoIndex = queue.FindIndex(q => q.EntityType == "ADVANCE_ORDER");
            int saleIndex = queue.FindIndex(q => q.EntityType == "Order" || q.EntityType == "ORDER");
            Assert(aoIndex >= 0 && saleIndex > aoIndex, $"Advance order must sync before its sale (queue: {string.Join(",", queue.Select(q => q.EntityType))}).");
            foreach (var item in queue)
            {
                bool ok = await syncSvc.UploadTransactionAsync(item, onlineHttp);
                Assert(ok, $"Upload of {item.EntityType} failed.");
            }
            // Replay the whole queue (e.g. lost acknowledgements) — must not duplicate anything.
            foreach (var item in queue)
                await syncSvc.UploadTransactionAsync(item, onlineHttp);
        }

        var srvAo = await serverDb.AdvanceOrders.AsNoTracking().Include(o => o.Payments).SingleAsync();
        Assert(srvAo.FulfillmentStatus == FulfillmentStatuses.Fulfilled && srvAo.AmountPaid == 10000m && srvAo.PaymentStatus == PaymentStatuses.Paid,
            $"Server order must be FULFILLED/PAID (got {srvAo.FulfillmentStatus}/{srvAo.PaymentStatus} {srvAo.AmountPaid}).");
        Assert(srvAo.Payments.Count == 2, $"Server must hold exactly 2 payments (got {srvAo.Payments.Count}).");
        var srvOrders = await serverDb.Orders.AsNoTracking().ToListAsync();
        Assert(srvOrders.Count == 1 && srvOrders[0].TotalAmount == 10000m, $"Exactly one 10,000 sale must exist (got {srvOrders.Count}).");
        Assert(srvAo.SaleOrderId == srvOrders[0].OrderId, "Advance order must link to its sale.");
        var srvCashIn = await serverDb.CashDrawerMovements.AsNoTracking().Where(m => m.MovementType == "CASH_IN").SumAsync(m => (double)m.Amount);
        Assert((decimal)srvCashIn == 10000m, $"Server drawer must record 10,000 of deposits as cash-in (got {srvCashIn}).");
        var collections = ((await aoCtrl.Collections(BusinessDayClock.ManilaNow().AddDays(-1), BusinessDayClock.ManilaNow().AddDays(1))).Result as OkObjectResult)?.Value as List<AdvanceOrderPaymentDto>;
        Assert(collections?.Sum(c => c.Amount) == 10000m, "Collections report must total 10,000.");
        Assert(advanceCalls >= 2, "Advance order entries must have been uploaded.");

        using (var db = new LocalPosDbContext())
        {
            Assert(await db.AdvanceOrderPayments.AllAsync(p => p.SyncStatus == "SYNCED"), "All local payments must be marked SYNCED.");
            Assert((await db.AdvanceOrders.SingleAsync()).SyncStatus == "SYNCED", "Local order must be marked SYNCED.");
        }

        // Shift sales: the release sale counts once; deposits are not sales and DEPOSIT is not a tender to declare.
        var cashCtrl = CreateController(serverDb, "manager1", "Manager");
        var srvShiftDto = ((await cashCtrl.GetCurrentShift(1)).Result as OkObjectResult)?.Value as CashDrawerShiftDto;
        Assert(srvShiftDto != null, "Server shift snapshot must load.");
        Assert(srvShiftDto!.TotalNetSales == 10000m, $"Shift net sales must be 10,000 (got {srvShiftDto.TotalNetSales}).");
        Assert(srvShiftDto.PaymentReconciliations.All(r => r.PaymentMethodCode != AdvanceOrderConstants.DepositPaymentMethod), "Server reconciliation must not list DEPOSIT.");
    }
}
