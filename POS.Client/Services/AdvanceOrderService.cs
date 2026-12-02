using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using POS.Client.Data;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Client.Services;

/// <summary>
/// Advance (made-to-order) orders with downpayments. The order is stored once; every payment is an append-only
/// ledger entry. Nothing here creates a sale: the single sale is created at fulfillment through the normal
/// checkout, settled by a DEPOSIT split (see <see cref="BuildReleaseSale"/>).
/// Writes go to SQLite first and are queued in the sync outbox, so they survive being offline.
/// </summary>
public class AdvanceOrderService(PosSessionService session, HttpClient http)
{
    private static readonly TimeSpan OnlineTimeout = TimeSpan.FromSeconds(8);

    public record Result(bool Success, string? Error, AdvanceOrderDto? Order = null)
    {
        public static Result Fail(string error) => new(false, error);
    }

    // ---------- Queries ----------

    public async Task<List<AdvanceOrderDto>> ListLocalAsync(string? search = null)
    {
        using var db = OpenDb();
        var orders = await db.AdvanceOrders.AsNoTracking().OrderByDescending(o => o.CreatedAt).Take(500).ToListAsync();
        if (!string.IsNullOrWhiteSpace(search))
        {
            string s = search.Trim();
            orders = orders.Where(o => o.ReferenceNumber.Contains(s, StringComparison.OrdinalIgnoreCase)
                                       || (o.CustomerName ?? "").Contains(s, StringComparison.OrdinalIgnoreCase)
                                       || (o.CustomerPhone ?? "").Contains(s, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var ids = orders.Select(o => o.AdvanceOrderId).ToList();
        var payments = await db.AdvanceOrderPayments.AsNoTracking().Where(p => ids.Contains(p.AdvanceOrderId)).ToListAsync();
        return orders.Select(o => ToDto(o, payments.Where(p => p.AdvanceOrderId == o.AdvanceOrderId))).ToList();
    }

    public async Task<AdvanceOrderDto?> GetLocalAsync(string advanceOrderId)
    {
        using var db = OpenDb();
        return await LoadDtoAsync(db, advanceOrderId);
    }

    // ---------- Create ----------

    /// <summary>Saves the order and its downpayment together. <paramref name="cart"/> is the priced cart snapshot.</summary>
    public async Task<Result> CreateAsync(OrderCreateDto cart, decimal totalAmount, decimal downpayment, string paymentMethod,
        decimal tendered, string? paymentReference, string customerName, string? customerPhone, DateTime? pickupDate, string? notes)
    {
        var (terminal, cashier, sessionError) = RequireSession();
        if (sessionError != null) return Result.Fail(sessionError);
        if (cart.Items.Count == 0) return Result.Fail("Add the ordered items first.");
        if (string.IsNullOrWhiteSpace(customerName)) return Result.Fail("Customer name is required for an advance order.");
        totalAmount = AdvanceOrderLedger.Round(totalAmount);
        string? amountError = AdvanceOrderLedger.ValidateCollection(downpayment, totalAmount, 0m);
        if (amountError != null) return Result.Fail(amountError);

        // Snapshot only the priced cart: payment, shift and offline numbering are decided at fulfillment.
        var snapshot = JsonSerializer.Deserialize<OrderCreateDto>(JsonSerializer.Serialize(cart))!;
        snapshot.Splits = null;
        snapshot.AdvanceOrderId = null;
        snapshot.ShiftId = null;
        snapshot.ClientShiftId = null;
        snapshot.OfflineOrderNumber = null;
        snapshot.OfflineInvoiceNumber = null;
        snapshot.TransactionTimestamp = null;
        snapshot.CustomerName ??= customerName.Trim();
        string? licenseError = await LicenseGateAsync(terminal!.TerminalId);
        if (licenseError != null) return Result.Fail(licenseError);

        await LocalPosDbContext.WriteLock.WaitAsync();
        try
        {
            using var db = OpenDb();
            using var tx = await db.Database.BeginTransactionAsync();
            var shift = await ShiftSession.GetLocalActiveOpenShiftAsync(db, terminal!.TerminalId);
            string? gateError = await ValidateShiftGateAsync(db, shift, terminal, cashier!);
            if (gateError != null) { await tx.RollbackAsync(); return Result.Fail(gateError); }
            var (payment, paymentError) = BuildPayment(shift, cashier!, terminal.TerminalId, "", downpayment, paymentMethod, tendered, paymentReference);
            if (paymentError != null) { await tx.RollbackAsync(); return Result.Fail(paymentError); }

            var now = BusinessDayClock.ManilaNow();
            var order = new LocalAdvanceOrder
            {
                AdvanceOrderId = Guid.NewGuid().ToString(),
                ReferenceNumber = $"AO{terminal.TerminalId:D2}-{now:yyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                BranchId = terminal.BranchId,
                OutletId = terminal.OutletId,
                TerminalId = terminal.TerminalId,
                CashierId = cashier!,
                CustomerName = customerName.Trim(),
                CustomerPhone = string.IsNullOrWhiteSpace(customerPhone) ? null : customerPhone.Trim(),
                Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
                PickupDate = pickupDate,
                TotalAmount = totalAmount,
                FulfillmentStatus = FulfillmentStatuses.PendingFulfillment,
                CreatedAt = now,
                UpdatedAt = now,
                CartJson = JsonSerializer.Serialize(snapshot),
                SyncStatus = "PENDING"
            };
            payment!.AdvanceOrderId = order.AdvanceOrderId;
            payment.PaidAt = now;
            db.AdvanceOrders.Add(order);
            db.AdvanceOrderPayments.Add(payment);
            AddDepositCashMovement(db, shift!, payment, order.ReferenceNumber, refund: false);

            var dto = ToDto(order, new[] { payment });
            db.SyncOutboxes.Add(Outbox("ADVANCE_ORDER", order.AdvanceOrderId, dto, now));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return new Result(true, null, dto);
        }
        finally
        {
            LocalPosDbContext.WriteLock.Release();
        }
    }

    // ---------- Collect / refund ----------

    public async Task<Result> CollectAsync(string advanceOrderId, decimal amount, string paymentMethod, decimal tendered, string? paymentReference)
    {
        var (terminal, cashier, sessionError) = RequireSession();
        if (sessionError != null) return Result.Fail(sessionError);

        string? Validate(LocalAdvanceOrder order, List<AdvanceOrderPaymentDto> ledger) =>
            !FulfillmentStatuses.IsOpen(order.FulfillmentStatus)
                ? $"Order is {order.FulfillmentStatus}; payments are closed."
                : AdvanceOrderLedger.ValidateCollection(amount, order.TotalAmount, AdvanceOrderLedger.NetPaid(ledger));

        return await RecordEntryAsync(advanceOrderId, terminal!, refund: false, Validate,
            (shift, _) => BuildPayment(shift, cashier!, terminal!.TerminalId, advanceOrderId, amount, paymentMethod, tendered, paymentReference));
    }

    /// <summary>Refunds (part of) a collected payment. Requires a supervisor PIN; refunds go out in the original method.</summary>
    public async Task<Result> RefundAsync(string advanceOrderId, string paymentId, decimal amount, string reason, string supervisorPin)
    {
        var (terminal, cashier, sessionError) = RequireSession();
        if (sessionError != null) return Result.Fail(sessionError);
        if (string.IsNullOrWhiteSpace(reason)) return Result.Fail("A refund reason is required.");
        var supervisor = await ShiftSession.VerifySupervisorPinOfflineAsync(supervisorPin);
        if (!supervisor.Valid) return Result.Fail("Invalid supervisor PIN or the user is not a supervisor.");

        string? Validate(LocalAdvanceOrder order, List<AdvanceOrderPaymentDto> ledger) =>
            order.FulfillmentStatus == FulfillmentStatuses.Fulfilled
                ? "A fulfilled order is refunded through the sale's return process."
                : AdvanceOrderLedger.ValidateRefund(amount, ledger.FirstOrDefault(p => p.PaymentId == paymentId), AdvanceOrderLedger.RefundedAgainst(ledger, paymentId));

        return await RecordEntryAsync(advanceOrderId, terminal!, refund: true, Validate, (shift, ledger) =>
        {
            var original = ledger.First(p => p.PaymentId == paymentId);
            var (refund, refundError) = BuildPayment(shift, cashier!, terminal!.TerminalId, advanceOrderId, amount, original.PaymentMethod, amount, original.ReferenceNumber);
            if (refundError != null) return (null, refundError);
            if (IsCash(refund!.PaymentMethod) && amount > shift!.ExpectedBalance) return (null, "Insufficient cash in the drawer for this refund.");
            refund.Kind = AdvanceOrderPaymentKinds.Refund;
            refund.RefundOfPaymentId = paymentId;
            refund.Reason = reason.Trim();
            refund.ApprovedBy = supervisor.Username;
            refund.SupervisorPinHash = supervisor.PinHash;
            return (refund, null);
        });
    }

    /// <summary>
    /// Validate and build under the SQLite write lock, post to the server without holding it (the server row lock
    /// is what stops two terminals over-collecting), then re-validate against the latest ledger and save.
    /// </summary>
    private async Task<Result> RecordEntryAsync(string advanceOrderId, TerminalConfigDto terminal, bool refund,
        Func<LocalAdvanceOrder, List<AdvanceOrderPaymentDto>, string?> validate,
        Func<LocalCashDrawerShift?, List<AdvanceOrderPaymentDto>, (LocalAdvanceOrderPayment? Entry, string? Error)> build)
    {
        string? licenseError = await LicenseGateAsync(terminal.TerminalId);
        if (licenseError != null) return Result.Fail(licenseError);
        LocalAdvanceOrderPayment entry;
        bool tryOnline;
        await LocalPosDbContext.WriteLock.WaitAsync();
        try
        {
            using var db = OpenDb();
            var order = await db.AdvanceOrders.AsNoTracking().FirstOrDefaultAsync(o => o.AdvanceOrderId == advanceOrderId);
            if (order == null) return Result.Fail("Advance order not found on this terminal.");
            if (order.BranchId != terminal.BranchId) return Result.Fail("This advance order belongs to another branch.");
            var ledger = await LedgerAsync(db, advanceOrderId);
            string? error = validate(order, ledger);
            if (error != null) return Result.Fail(error);

            var shift = await ShiftSession.GetLocalActiveOpenShiftAsync(db, terminal.TerminalId, asNoTracking: true);
            string? gateError = await ValidateShiftGateAsync(db, shift, terminal, session.Username!.Trim());
            if (gateError != null) return Result.Fail(gateError);
            var built = build(shift, ledger);
            if (built.Error != null) return Result.Fail(built.Error);
            entry = built.Entry!;
            entry.PaidAt = BusinessDayClock.ManilaNow();
            // An offline (unsynced) shift or order cannot be posted directly; the outbox orders it after the shift.
            tryOnline = order.SyncStatus == "SYNCED" && shift!.ShiftId > 0
                && !await HasQueuedAdvanceItemsAsync(db, advanceOrderId);
        }
        finally
        {
            LocalPosDbContext.WriteLock.Release();
        }

        var online = tryOnline
            ? await TryPostOnlineAsync($"api/advance-orders/{Uri.EscapeDataString(advanceOrderId)}/payments", ToPaymentDto(entry))
            : default;
        if (online.Rejected) return Result.Fail(online.Error!);

        await LocalPosDbContext.WriteLock.WaitAsync();
        try
        {
            using var db = OpenDb();
            var order = await db.AdvanceOrders.FirstAsync(o => o.AdvanceOrderId == advanceOrderId);
            if (!online.Accepted)
            {
                // Something may have changed while we were offline-checking; never save a now-invalid entry locally.
                string? error = validate(order, await LedgerAsync(db, advanceOrderId));
                if (error != null) return Result.Fail(error);
            }
            var shift = await ShiftSession.GetLocalActiveOpenShiftAsync(db, terminal.TerminalId);
            if (shift == null) return Result.Fail("Open a cash drawer shift before taking advance-order payments.");
            return await SaveEntryAsync(db, order, entry, shift, online.Accepted, refund);
        }
        finally
        {
            LocalPosDbContext.WriteLock.Release();
        }
    }

    /// <summary>Same drawer rules as a normal checkout: confirmed opening, current business day, no Z-reading lock. License is checked before the write lock.</summary>
    private static async Task<string?> ValidateShiftGateAsync(LocalPosDbContext db, LocalCashDrawerShift? shift, TerminalConfigDto terminal, string cashier)
    {
        if (shift == null || !shift.OpeningConfirmed) return "Open a cash drawer shift and confirm the opening float first.";
        if (shift.BranchId != terminal.BranchId) return "Open shift branch does not match the active terminal branch.";
        if (BusinessDayClock.IsPreviousBusinessDateShift(shift.OpenedAt, BusinessDayClock.UtcNow(), shift.BusinessDate))
            return TerminalClosingLockDto.FormatUnresolvedPreviousDayShiftMessage(
                BusinessDayClock.GetShiftBusinessDateString(shift.OpenedAt, shift.BusinessDate), shift.CashierId, shift.RecoveryStatus, shift.UnverifiedCashReason);
        var cfg = await db.TerminalConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.TerminalId == terminal.TerminalId);
        if (cfg == null) return null;
        var nowUtc = BusinessDayClock.UtcNow();
        var nowTicks = BusinessDayClock.TickCount64();
        var restrictions = await ShiftSession.GetLocalActiveCashierRestrictionsAsync(db, cfg.TerminalId, nowUtc, nowTicks);
        var lockStatus = BusinessDayClock.EvaluateLock(
            terminalId: cfg.TerminalId,
            closedBusinessDate: cfg.ClosedBusinessDate,
            lockedByCashier: cfg.ClosingLockedByCashier,
            lockedAtUtc: cfg.ClosingLockedAtUtc,
            unlockAtUtc: cfg.ClosingUnlockAtUtc,
            candidateCashierUsername: cashier,
            authoritativeServerUtc: null,
            deviceUtcNow: nowUtc,
            currentTickCount64: nowTicks,
            lockedAtTickCount64: cfg.ClosingLockedTickCount64,
            lastKnownServerUtc: cfg.LastKnownServerUtc,
            lastKnownServerTickCount64: cfg.LastKnownServerTickCount64,
            additionalClosedCashiersToday: restrictions.Select(r => r.CashierId));
        return lockStatus.IsCashierRestricted || lockStatus.IsTerminalLocked
            ? lockStatus.CashierRestrictionMessage ?? lockStatus.LockMessage ?? "POS Terminal is locked for the remainder of the current business day."
            : null;
    }

    private static async Task<string?> LicenseGateAsync(int terminalId)
    {
        var license = await ClientLicenseService.CheckOperationalGateAsync(terminalId);
        return license.Allowed ? null : license.ErrorMessage ?? "Terminal license is not valid for taking payments.";
    }

    private static Task<bool> HasQueuedAdvanceItemsAsync(LocalPosDbContext db, string advanceOrderId) =>
        db.SyncOutboxes.AsNoTracking().AnyAsync(o => o.Status != "SYNCED"
            && o.EntityType.StartsWith("ADVANCE_") && (o.EntityId == advanceOrderId || o.PayloadJson.Contains(advanceOrderId)));

    // ---------- Status ----------

    /// <summary>PROCESSING / READY_FOR_PICKUP / CANCELLED. Cancelling needs a supervisor PIN and a zero net balance paid.</summary>
    public async Task<Result> SetStatusAsync(string advanceOrderId, string targetStatus, string? reason = null, string? supervisorPin = null)
    {
        var (terminal, cashier, sessionError) = RequireSession();
        if (sessionError != null) return Result.Fail(sessionError);
        bool cancelling = targetStatus == FulfillmentStatuses.Cancelled;
        string? pinHash = null;
        if (cancelling)
        {
            if (string.IsNullOrWhiteSpace(reason)) return Result.Fail("A cancellation reason is required.");
            var supervisor = await ShiftSession.VerifySupervisorPinOfflineAsync(supervisorPin);
            if (!supervisor.Valid) return Result.Fail("Invalid supervisor PIN or the user is not a supervisor.");
            pinHash = supervisor.PinHash;
        }

        await LocalPosDbContext.WriteLock.WaitAsync();
        try
        {
            using var db = OpenDb();
            var order = await db.AdvanceOrders.FirstOrDefaultAsync(o => o.AdvanceOrderId == advanceOrderId);
            if (order == null) return Result.Fail("Advance order not found on this terminal.");
            if (order.BranchId != terminal!.BranchId) return Result.Fail("This advance order belongs to another branch.");
            if (order.FulfillmentStatus == targetStatus) return new Result(true, null, await LoadDtoAsync(db, advanceOrderId));
            var ledger = await LedgerAsync(db, advanceOrderId);
            string? error = AdvanceOrderLedger.ValidateStatusChange(order.FulfillmentStatus, targetStatus, AdvanceOrderLedger.NetPaid(ledger));
            if (error != null) return Result.Fail(error);

            var now = BusinessDayClock.ManilaNow();
            var update = new AdvanceOrderStatusUpdateDto
            {
                AdvanceOrderId = advanceOrderId,
                FulfillmentStatus = targetStatus,
                Reason = reason?.Trim(),
                ChangedBy = cashier!,
                SupervisorPinHash = pinHash,
                TerminalId = terminal.TerminalId,
                ChangedAt = now
            };
            order.FulfillmentStatus = targetStatus;
            order.UpdatedAt = now;
            if (cancelling)
            {
                order.CancelledAt = now;
                order.CancelledBy = cashier;
                order.CancelReason = reason!.Trim();
            }
            db.SyncOutboxes.Add(Outbox("ADVANCE_STATUS", advanceOrderId, update, now));
            await db.SaveChangesAsync();
            return new Result(true, null, await LoadDtoAsync(db, advanceOrderId));
        }
        finally
        {
            LocalPosDbContext.WriteLock.Release();
        }
    }

    // ---------- Fulfillment ----------

    /// <summary>
    /// Builds the one and only sale of the order: the original cart, settled entirely by a DEPOSIT split equal to
    /// the collected payments. OfflineCheckoutService validates it and marks the order FULFILLED atomically.
    /// </summary>
    public (OrderCreateDto? Sale, string? Error) BuildReleaseSale(AdvanceOrderDto order, long? shiftId, string? clientShiftId)
    {
        var (terminal, cashier, sessionError) = RequireSession();
        if (sessionError != null) return (null, sessionError);
        if (order.BranchId != terminal!.BranchId) return (null, "This advance order belongs to another branch.");
        if (order.Balance > 0m) return (null, $"Collect the remaining balance of ₱{order.Balance:N2} first.");
        OrderCreateDto? sale;
        try { sale = JsonSerializer.Deserialize<OrderCreateDto>(order.CartJson); }
        catch (JsonException) { sale = null; }
        if (sale == null || sale.Items.Count == 0) return (null, "The saved order items could not be read.");

        sale.BranchId = terminal.BranchId;
        sale.OutletId = terminal.OutletId;
        sale.TerminalId = terminal.TerminalId;
        sale.CashierId = cashier!;
        sale.ShiftId = shiftId;
        sale.ClientShiftId = clientShiftId;
        sale.OfflineOrderNumber = null;
        sale.OfflineInvoiceNumber = null;
        sale.TransactionTimestamp = null;
        sale.AdvanceOrderId = order.AdvanceOrderId;
        sale.Splits = new List<PaymentSplitDto>
        {
            new() { PaymentMethod = AdvanceOrderConstants.DepositPaymentMethod, Amount = order.AmountPaid, AmountTendered = order.AmountPaid, ReferenceNumber = order.ReferenceNumber }
        };
        return (sale, null);
    }

    // ---------- Server refresh ----------

    /// <summary>
    /// Pulls the branch's advance orders so any terminal can collect or release them. Never overwrites local
    /// changes that are still waiting to sync.
    /// </summary>
    public async Task<string?> RefreshFromServerAsync()
    {
        if (!DeviceActivationService.HasValidOnlineBearerToken(http, session)) return "Offline: showing orders saved on this terminal.";
        ShiftSession.AttachActiveTerminalTokenIfMissing(http);
        List<AdvanceOrderDto>? remote;
        try
        {
            using var cts = new CancellationTokenSource(OnlineTimeout);
            remote = await http.GetFromJsonAsync<List<AdvanceOrderDto>>("api/advance-orders?take=500", cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return "Server unreachable: showing orders saved on this terminal.";
        }
        if (remote == null) return null;

        await LocalPosDbContext.WriteLock.WaitAsync();
        try
        {
            using var db = OpenDb();
            var pendingOutbox = await db.SyncOutboxes.AsNoTracking()
                .Where(o => o.Status != "SYNCED" && (o.EntityType == "Order" || o.EntityType == "ORDER" || o.EntityType.StartsWith("ADVANCE_")))
                .Select(o => new { o.EntityId, o.PayloadJson }).ToListAsync();
            foreach (var r in remote)
            {
                var local = await db.AdvanceOrders.FirstOrDefaultAsync(o => o.AdvanceOrderId == r.AdvanceOrderId);
                bool hasPending = pendingOutbox.Any(o => o.EntityId == r.AdvanceOrderId || o.PayloadJson.Contains(r.AdvanceOrderId));
                if (local == null)
                {
                    db.AdvanceOrders.Add(new LocalAdvanceOrder
                    {
                        AdvanceOrderId = r.AdvanceOrderId,
                        ReferenceNumber = r.ReferenceNumber,
                        BranchId = r.BranchId,
                        OutletId = r.OutletId,
                        TerminalId = r.TerminalId,
                        CashierId = r.CashierId,
                        CustomerName = r.CustomerName,
                        CustomerPhone = r.CustomerPhone,
                        Notes = r.Notes,
                        PickupDate = r.PickupDate,
                        TotalAmount = r.TotalAmount,
                        CreatedAt = r.CreatedAt,
                        CartJson = r.CartJson,
                        SyncStatus = "SYNCED",
                        UpdatedAt = r.CreatedAt
                    });
                    local = db.AdvanceOrders.Local.First(o => o.AdvanceOrderId == r.AdvanceOrderId);
                }
                // A locally released order already issued its invoice; never reopen it from a lagging server copy.
                bool releasedHere = local.FulfillmentStatus == FulfillmentStatuses.Fulfilled && r.FulfillmentStatus != FulfillmentStatuses.Fulfilled;
                if (!hasPending && !releasedHere)
                {
                    local.FulfillmentStatus = r.FulfillmentStatus;
                    local.FulfilledAt = r.FulfilledAt;
                    local.FulfilledBy = r.FulfilledBy;
                    local.SaleTransactionId = r.SaleTransactionId;
                    local.SaleInvoiceNumber = r.SaleInvoiceNumber;
                    local.CancelledAt = r.CancelledAt;
                    local.CancelledBy = r.CancelledBy;
                    local.CancelReason = r.CancelReason;
                    local.SyncStatus = "SYNCED";
                }

                var knownIds = (await db.AdvanceOrderPayments.Where(p => p.AdvanceOrderId == r.AdvanceOrderId).ToListAsync())
                    .ToDictionary(p => p.PaymentId);
                foreach (var p in r.Payments)
                {
                    if (knownIds.TryGetValue(p.PaymentId, out var existing)) { existing.SyncStatus = "SYNCED"; continue; }
                    db.AdvanceOrderPayments.Add(new LocalAdvanceOrderPayment
                    {
                        PaymentId = p.PaymentId,
                        AdvanceOrderId = p.AdvanceOrderId,
                        Kind = p.Kind,
                        RefundOfPaymentId = p.RefundOfPaymentId,
                        Amount = p.Amount,
                        TenderedAmount = p.TenderedAmount,
                        ChangeAmount = p.ChangeAmount,
                        PaymentMethod = p.PaymentMethod,
                        ReferenceNumber = p.ReferenceNumber,
                        PaidAt = p.PaidAt,
                        CashierId = p.CashierId,
                        TerminalId = p.TerminalId,
                        ShiftId = p.ShiftId,
                        ClientShiftId = p.ClientShiftId,
                        ApprovedBy = p.ApprovedBy,
                        Reason = p.Reason,
                        SyncStatus = "SYNCED"
                    });
                }
            }
            await db.SaveChangesAsync();
            return null;
        }
        finally
        {
            LocalPosDbContext.WriteLock.Release();
        }
    }

    // ---------- Helpers ----------

    private static LocalPosDbContext OpenDb()
    {
        var db = new LocalPosDbContext();
        db.InitializeDatabase();
        return db;
    }

    private (POS.Shared.Models.TerminalConfigDto? Terminal, string? Cashier, string? Error) RequireSession()
    {
        var t = session.Terminal;
        if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(session.Username) || t == null || t.TerminalId <= 0 || t.BranchId <= 0 || t.OutletId <= 0)
            return (null, null, "Cashier session or assigned terminal is invalid. Please sign in again.");
        if (!PosPermissions.IsApprovedClientRole(session.Role))
            return (null, null, "Your role is not allowed to take advance-order payments.");
        return (t, session.Username.Trim(), null);
    }

    private static bool IsCash(string? method) => string.Equals(method?.Trim(), "CASH", StringComparison.OrdinalIgnoreCase);

    private static (LocalAdvanceOrderPayment? Payment, string? Error) BuildPayment(LocalCashDrawerShift? shift, string cashier, int terminalId,
        string advanceOrderId, decimal amount, string method, decimal tendered, string? reference)
    {
        if (shift == null) return (null, "Open a cash drawer shift before taking advance-order payments.");
        if (!string.Equals(shift.CashierId, cashier, StringComparison.OrdinalIgnoreCase))
            return (null, "Only the cashier who owns the open drawer shift can take payments on this terminal.");
        method = string.IsNullOrWhiteSpace(method) ? "CASH" : method.Trim().ToUpperInvariant();
        if (method == AdvanceOrderConstants.DepositPaymentMethod) return (null, "Choose how the customer is paying.");
        bool isCash = IsCash(method);
        if (isCash && tendered < amount) return (null, $"Amount tendered (₱{tendered:N2}) is less than the payment (₱{amount:N2}).");
        return (new LocalAdvanceOrderPayment
        {
            PaymentId = Guid.NewGuid().ToString(),
            AdvanceOrderId = advanceOrderId,
            Kind = AdvanceOrderPaymentKinds.Payment,
            Amount = amount,
            TenderedAmount = isCash ? tendered : amount,
            ChangeAmount = isCash ? AdvanceOrderLedger.Round(tendered - amount) : 0m,
            PaymentMethod = method,
            ReferenceNumber = isCash || string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
            CashierId = cashier,
            TerminalId = terminalId,
            ShiftId = shift.ShiftId > 0 ? shift.ShiftId : null,
            ClientShiftId = shift.ClientShiftId,
            SyncStatus = "PENDING"
        }, null);
    }

    /// <summary>Cash deposits move drawer cash but are not sales, so they post as cash movements.</summary>
    private static void AddDepositCashMovement(LocalPosDbContext db, LocalCashDrawerShift shift, LocalAdvanceOrderPayment payment, string orderReference, bool refund)
    {
        if (!IsCash(payment.PaymentMethod)) return;
        var now = payment.PaidAt;
        var movement = new LocalCashDrawerMovement
        {
            ClientMovementId = Guid.NewGuid().ToString("N"),
            ShiftId = shift.ShiftId,
            BranchId = shift.BranchId,
            TerminalId = shift.TerminalId,
            MovementType = refund ? "CASH_OUT" : "CASH_IN",
            CategoryName = refund ? AdvanceOrderConstants.DepositRefundCashMovementCategory : AdvanceOrderConstants.DepositCashMovementCategory,
            Amount = payment.Amount,
            Reason = $"{(refund ? "Deposit refund" : "Customer deposit")} for advance order {orderReference}",
            ReferenceNumber = $"{(refund ? "COU" : "CIN")}-AO-{now:yyMMdd}-{payment.PaymentId[..6].ToUpperInvariant()}",
            Status = "POSTED",
            CreatedBy = payment.CashierId,
            AuthorizedBy = payment.ApprovedBy ?? payment.CashierId,
            ApprovedBy = payment.ApprovedBy,
            SupervisorPinHash = payment.SupervisorPinHash,
            CreatedAt = now,
            ApprovedAt = payment.ApprovedBy != null ? now : null,
            PostedAt = now,
            SyncStatus = "PENDING"
        };
        db.CashDrawerMovements.Add(movement);
        if (refund) shift.TotalCashOut += movement.Amount;
        else shift.TotalCashIn += movement.Amount;
        shift.ExpectedBalance = shift.OpeningFloat + shift.TotalCashSales - shift.TotalCashRefunds
                                + shift.TotalCashIn - shift.TotalCashOut - shift.TotalCashDrops;
        db.SyncOutboxes.Add(new LocalSyncOutbox
        {
            EntityType = "CASH_MOVEMENT",
            EntityId = movement.ClientMovementId,
            PayloadJson = JsonSerializer.Serialize(movement),
            Status = "PENDING",
            RetryCount = 0,
            CreatedAt = now
        });
    }

    private async Task<Result> SaveEntryAsync(LocalPosDbContext db, LocalAdvanceOrder order, LocalAdvanceOrderPayment entry,
        LocalCashDrawerShift shift, bool alreadyOnServer, bool refund)
    {
        using var tx = await db.Database.BeginTransactionAsync();
        entry.SyncStatus = alreadyOnServer ? "SYNCED" : "PENDING";
        db.AdvanceOrderPayments.Add(entry);
        AddDepositCashMovement(db, shift, entry, order.ReferenceNumber, refund);
        order.UpdatedAt = entry.PaidAt;
        if (!alreadyOnServer)
            db.SyncOutboxes.Add(Outbox("ADVANCE_PAYMENT", entry.PaymentId, ToPaymentDto(entry), entry.PaidAt));
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return new Result(true, null, await LoadDtoAsync(db, order.AdvanceOrderId));
    }

    private readonly record struct OnlineOutcome(bool Accepted, bool Rejected, string? Error);

    /// <summary>
    /// Posts directly when the order is already on the server and nothing older is queued for it.
    /// A business rejection (4xx) is final; network/server failures fall back to the offline queue.
    /// </summary>
    private async Task<OnlineOutcome> TryPostOnlineAsync(string endpoint, object payload)
    {
        if (!DeviceActivationService.HasValidOnlineBearerToken(http, session)) return default;
        ShiftSession.AttachActiveTerminalTokenIfMissing(http);
        try
        {
            using var cts = new CancellationTokenSource(OnlineTimeout);
            using var response = await http.PostAsync(endpoint, JsonContent.Create(payload, payload.GetType()), cts.Token);
            if (response.IsSuccessStatusCode) return new OnlineOutcome(true, false, null);
            int code = (int)response.StatusCode;
            if (code is 400 or 403 or 409)
            {
                string body = await response.Content.ReadAsStringAsync();
                return new OnlineOutcome(false, true, string.IsNullOrWhiteSpace(body) ? $"Server rejected the payment (HTTP {code})." : body.Trim('"'));
            }
            return default;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return default;
        }
    }

    private static LocalSyncOutbox Outbox(string entityType, string entityId, object payload, DateTime now) => new()
    {
        EntityType = entityType,
        EntityId = entityId,
        PayloadJson = JsonSerializer.Serialize(payload, payload.GetType()),
        Status = "PENDING",
        RetryCount = 0,
        CreatedAt = now
    };

    private static async Task<List<AdvanceOrderPaymentDto>> LedgerAsync(LocalPosDbContext db, string advanceOrderId) =>
        (await db.AdvanceOrderPayments.AsNoTracking().Where(p => p.AdvanceOrderId == advanceOrderId && p.SyncStatus != AdvanceOrderConstants.ConflictSyncStatus).ToListAsync())
        .Select(ToPaymentDto).ToList();

    private static async Task<AdvanceOrderDto?> LoadDtoAsync(LocalPosDbContext db, string advanceOrderId)
    {
        var order = await db.AdvanceOrders.AsNoTracking().FirstOrDefaultAsync(o => o.AdvanceOrderId == advanceOrderId);
        if (order == null) return null;
        var payments = await db.AdvanceOrderPayments.AsNoTracking().Where(p => p.AdvanceOrderId == advanceOrderId).ToListAsync();
        return ToDto(order, payments);
    }

    public static AdvanceOrderPaymentDto ToPaymentDto(LocalAdvanceOrderPayment p) => new()
    {
        PaymentId = p.PaymentId,
        AdvanceOrderId = p.AdvanceOrderId,
        Kind = p.Kind,
        RefundOfPaymentId = p.RefundOfPaymentId,
        Amount = p.Amount,
        TenderedAmount = p.TenderedAmount,
        ChangeAmount = p.ChangeAmount,
        PaymentMethod = p.PaymentMethod,
        ReferenceNumber = p.ReferenceNumber,
        PaidAt = p.PaidAt,
        CashierId = p.CashierId,
        TerminalId = p.TerminalId,
        ShiftId = p.ShiftId,
        ClientShiftId = p.ClientShiftId,
        ApprovedBy = p.ApprovedBy,
        SupervisorPinHash = p.SupervisorPinHash,
        Reason = p.Reason,
        SyncStatus = p.SyncStatus
    };

    public static AdvanceOrderDto ToDto(LocalAdvanceOrder o, IEnumerable<LocalAdvanceOrderPayment> payments)
    {
        var history = payments.OrderBy(p => p.PaidAt).Select(ToPaymentDto).ToList();
        // Entries the server rejected stay visible in history but never count toward the balance.
        var ledger = history.Where(p => p.SyncStatus != AdvanceOrderConstants.ConflictSyncStatus).ToList();
        decimal netPaid = AdvanceOrderLedger.NetPaid(ledger);
        return new AdvanceOrderDto
        {
            AdvanceOrderId = o.AdvanceOrderId,
            ReferenceNumber = o.ReferenceNumber,
            BranchId = o.BranchId,
            OutletId = o.OutletId,
            TerminalId = o.TerminalId,
            CashierId = o.CashierId,
            CustomerName = o.CustomerName,
            CustomerPhone = o.CustomerPhone,
            Notes = o.Notes,
            PickupDate = o.PickupDate,
            TotalAmount = o.TotalAmount,
            AmountPaid = netPaid,
            Balance = AdvanceOrderLedger.Balance(o.TotalAmount, netPaid),
            PaymentStatus = AdvanceOrderLedger.PaymentStatusFor(o.TotalAmount, ledger),
            FulfillmentStatus = o.FulfillmentStatus,
            CreatedAt = o.CreatedAt,
            FulfilledAt = o.FulfilledAt,
            FulfilledBy = o.FulfilledBy,
            SaleTransactionId = o.SaleTransactionId,
            SaleInvoiceNumber = o.SaleInvoiceNumber,
            CancelledAt = o.CancelledAt,
            CancelledBy = o.CancelledBy,
            CancelReason = o.CancelReason,
            CartJson = o.CartJson,
            SyncStatus = o.SyncStatus,
            Payments = history
        };
    }

    /// <summary>Plain-text customer acknowledgement. It is not an official receipt; the invoice is issued at fulfillment.</summary>
    public static string FormatAcknowledgement(AdvanceOrderDto o, string? branchName, AdvanceOrderPaymentDto? latest = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(branchName ?? "");
        sb.AppendLine("ACKNOWLEDGEMENT RECEIPT");
        sb.AppendLine("NOT AN OFFICIAL RECEIPT / INVOICE");
        sb.AppendLine(new string('-', 32));
        sb.AppendLine($"Order No : {o.ReferenceNumber}");
        sb.AppendLine($"Customer : {o.CustomerName}");
        if (!string.IsNullOrWhiteSpace(o.CustomerPhone)) sb.AppendLine($"Phone    : {o.CustomerPhone}");
        if (o.PickupDate.HasValue) sb.AppendLine($"Pickup   : {o.PickupDate:yyyy-MM-dd}");
        sb.AppendLine(new string('-', 32));
        var cart = TryReadCart(o.CartJson);
        foreach (var item in cart?.Items ?? new())
            sb.AppendLine($"{item.Quantity:0.##} x {item.ProductName}");
        sb.AppendLine(new string('-', 32));
        sb.AppendLine($"Total    : P{o.TotalAmount:N2}");
        if (latest != null)
            sb.AppendLine($"{(AdvanceOrderLedger.IsRefund(latest.Kind) ? "Refunded" : "Received")} : P{latest.Amount:N2} {latest.PaymentMethod}");
        sb.AppendLine($"Paid     : P{o.AmountPaid:N2}");
        sb.AppendLine($"Balance  : P{o.Balance:N2}");
        sb.AppendLine($"Status   : {o.PaymentStatus} / {o.FulfillmentStatus}");
        sb.AppendLine($"Date     : {BusinessDayClock.ManilaNow():yyyy-MM-dd HH:mm}");
        sb.AppendLine("Official invoice is issued upon release.");
        return sb.ToString();
    }

    public static OrderCreateDto? TryReadCart(string? cartJson)
    {
        if (string.IsNullOrWhiteSpace(cartJson)) return null;
        try { return JsonSerializer.Deserialize<OrderCreateDto>(cartJson); }
        catch (JsonException) { return null; }
    }
}
