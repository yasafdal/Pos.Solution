using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using POS.Api.Models;
using POS.Shared.Constants;
using POS.Shared.Models;
using POS.Shared.Services;

namespace POS.Api.Controllers;

/// <summary>
/// Advance (made-to-order) orders with downpayments. Collections are an append-only ledger;
/// the sale itself is created exactly once at fulfillment through offline sale sync (DEPOSIT payment).
/// </summary>
[Route("api/advance-orders")]
[ApiController]
[Authorize(Policy = PosPermissions.ClientOperationsPolicy)]
public class AdvanceOrdersController(PosDbContext context) : ControllerBase
{
    private bool IsAdminOrManager => User.IsInRole("Admin") || User.IsInRole("Manager");

    private bool CanActForTerminal(int terminalId) =>
        User.FindFirst("terminal_id")?.Value == terminalId.ToString() || IsAdminOrManager;

    // Callers without a branch claim (e.g. a PIN login without a terminal) only see branch data as Admin or Manager.
    private bool CanSeeBranch(int branchId) =>
        User.IsInRole("Admin") || (int.TryParse(User.FindFirst("branch_id")?.Value, out int claimBranch) ? claimBranch == branchId : User.IsInRole("Manager"));

    /// <summary>Resolves the branch filter for reads; null result with forbid=true means the caller may not read.</summary>
    private (int? BranchId, bool Forbid) ScopeBranch(int? requested)
    {
        if (User.IsInRole("Admin")) return (requested, false);
        if (int.TryParse(User.FindFirst("branch_id")?.Value, out int claimBranch))
            return requested.HasValue && requested != claimBranch ? (null, true) : (claimBranch, false);
        return User.IsInRole("Manager") ? (requested, false) : (null, true);
    }

    /// <summary>The recorded cashier must be the caller, unless a terminal token or a supervisor posts on their behalf.</summary>
    private bool CanRecordAs(string? username, int terminalId) =>
        IsAdminOrManager
        || (string.Equals(User.FindFirst(ClaimTypes.Role)?.Value, "Terminal", StringComparison.OrdinalIgnoreCase) && User.FindFirst("terminal_id")?.Value == terminalId.ToString())
        || string.Equals(User.FindFirst(ClaimTypes.Name)?.Value, username?.Trim(), StringComparison.OrdinalIgnoreCase);

    [HttpPost]
    public async Task<ActionResult<AdvanceOrderDto>> Create([FromBody] AdvanceOrderDto dto)
    {
        if (dto == null || string.IsNullOrWhiteSpace(dto.AdvanceOrderId) || string.IsNullOrWhiteSpace(dto.ReferenceNumber)
            || string.IsNullOrWhiteSpace(dto.CashierId) || string.IsNullOrWhiteSpace(dto.CartJson))
            return BadRequest("Invalid advance order payload.");
        if (!CanActForTerminal(dto.TerminalId) || !CanSeeBranch(dto.BranchId) || !CanRecordAs(dto.CashierId, dto.TerminalId)) return Forbid();

        decimal total = dto.TotalAmount;
        if (total <= 0m || AdvanceOrderLedger.Round(total) != total)
            return BadRequest("Order total must be a positive amount with at most 2 decimal places.");
        try
        {
            var cart = JsonSerializer.Deserialize<OrderCreateDto>(dto.CartJson);
            if (cart?.Items == null || cart.Items.Count == 0) return BadRequest("Advance order must contain at least one item.");
        }
        catch (JsonException)
        {
            return BadRequest("Advance order cart is not valid.");
        }

        var initialPayments = dto.Payments ?? new List<AdvanceOrderPaymentDto>();
        decimal running = 0m;
        foreach (var p in initialPayments)
        {
            var shapeError = ValidatePaymentShape(p, dto.AdvanceOrderId);
            if (shapeError != null) return BadRequest(shapeError);
            if (p.Kind != AdvanceOrderPaymentKinds.Payment) return BadRequest("A new advance order can only carry collected payments.");
            if (!CanActForTerminal(p.TerminalId)) return Forbid();
            var error = AdvanceOrderLedger.ValidateCollection(p.Amount, total, running);
            if (error != null) return BadRequest(error);
            running += p.Amount;
        }

        var existing = await context.AdvanceOrders.AsNoTracking().Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.AdvanceOrderId == dto.AdvanceOrderId);
        if (existing != null)
        {
            if (existing.TerminalId != dto.TerminalId || existing.TotalAmount != total || existing.ReferenceNumber != dto.ReferenceNumber)
                return Conflict("Advance order identifier already belongs to different data. Nothing was overwritten.");
            return Ok(ToDto(existing)); // idempotent replay
        }

        var terminal = await context.Terminals.AsNoTracking().FirstOrDefaultAsync(t => t.TerminalId == dto.TerminalId);
        if (terminal == null || terminal.BranchId != dto.BranchId)
            return BadRequest("Invalid branch or terminal for this advance order.");

        var paymentIds = initialPayments.Select(p => p.PaymentId).ToList();
        if (paymentIds.Distinct().Count() != paymentIds.Count || await context.AdvanceOrderPayments.AnyAsync(p => paymentIds.Contains(p.PaymentId)))
            return Conflict("Payment identifier already used. Nothing was overwritten.");

        var now = BusinessDayClock.UtcNow();
        var order = new AdvanceOrder
        {
            AdvanceOrderId = dto.AdvanceOrderId.Trim(),
            ReferenceNumber = dto.ReferenceNumber.Trim(),
            BranchId = dto.BranchId,
            OutletId = terminal.OutletId,
            TerminalId = dto.TerminalId,
            CashierId = dto.CashierId.Trim(),
            CustomerName = Clip(dto.CustomerName, 200),
            CustomerPhone = Clip(dto.CustomerPhone, 50),
            Notes = Clip(dto.Notes, 500),
            PickupDate = dto.PickupDate.HasValue ? BusinessDayClock.NormalizeLocal(dto.PickupDate.Value) : null,
            TotalAmount = total,
            AmountPaid = AdvanceOrderLedger.Round(running),
            PaymentStatus = AdvanceOrderLedger.PaymentStatusFor(total, running, hadRefunds: false),
            FulfillmentStatus = FulfillmentStatuses.PendingFulfillment,
            CreatedAt = dto.CreatedAt == default ? BusinessDayClock.ManilaNow() : BusinessDayClock.NormalizeLocal(dto.CreatedAt),
            ServerReceivedAtUtc = now,
            UpdatedAt = now,
            CartJson = dto.CartJson
        };
        foreach (var p in initialPayments)
            order.Payments.Add(await MapPaymentAsync(p, now, approvedBy: null));

        context.AdvanceOrders.Add(order);
        AddAudit(order.AdvanceOrderId, "CREATED", $"Total ₱{total:N2}, downpayment ₱{running:N2}", order.CashierId, null, order.TerminalId, now);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A concurrent retry of this same order may have committed first: answer it as a replay.
            context.ChangeTracker.Clear();
            var committed = await context.AdvanceOrders.AsNoTracking().Include(o => o.Payments)
                .FirstOrDefaultAsync(o => o.AdvanceOrderId == order.AdvanceOrderId);
            if (committed != null && committed.TerminalId == dto.TerminalId && committed.TotalAmount == total && committed.ReferenceNumber == order.ReferenceNumber)
                return Ok(ToDto(committed));
            return Conflict("Advance order or payment identifier was saved concurrently. Retry to confirm.");
        }
        return Ok(ToDto(order));
    }

    [HttpPost("{id}/payments")]
    public async Task<ActionResult<AdvanceOrderDto>> AddPayment(string id, [FromBody] AdvanceOrderPaymentDto dto)
    {
        var shapeError = ValidatePaymentShape(dto, id);
        if (shapeError != null) return BadRequest(shapeError);
        if (!CanActForTerminal(dto.TerminalId) || !CanRecordAs(dto.CashierId, dto.TerminalId)) return Forbid();

        var replay = await ReplayPaymentAsync(dto);
        if (replay != null) return replay;

        bool isRefund = dto.Kind == AdvanceOrderPaymentKinds.Refund;
        string? approvedBy = null;
        if (isRefund)
        {
            if (string.IsNullOrWhiteSpace(dto.Reason)) return BadRequest("A refund reason is required.");
            approvedBy = await VerifySupervisorAsync(context, dto.SupervisorPinHash);
            if (approvedBy == null) return StatusCode(StatusCodes.Status403Forbidden, "Supervisor approval is required to refund a payment.");
        }

        using var tx = await context.Database.BeginTransactionAsync(context.Database.IsNpgsql()
            ? System.Data.IsolationLevel.ReadCommitted
            : System.Data.IsolationLevel.Serializable);
        try
        {
            // Row lock serializes collections from different terminals so the balance can never be over-collected.
            var order = await LockOrderAsync(context, id);
            if (order == null) return NotFound("Advance order is not synchronized yet.");
            if (!CanSeeBranch(order.BranchId)) return Forbid();

            var ledger = order.Payments.Select(ToPaymentDto).ToList();
            decimal netPaid = AdvanceOrderLedger.NetPaid(ledger);
            if (isRefund)
            {
                if (order.FulfillmentStatus == FulfillmentStatuses.Fulfilled)
                    return Conflict("This order was already released as a sale; use Returns for refunds.");
                var original = ledger.FirstOrDefault(p => p.PaymentId == dto.RefundOfPaymentId);
                var refundError = AdvanceOrderLedger.ValidateRefund(dto.Amount, original,
                    AdvanceOrderLedger.RefundedAgainst(ledger, dto.RefundOfPaymentId ?? string.Empty));
                if (refundError != null) return Conflict(refundError);
                if (!string.Equals(original!.PaymentMethod, dto.PaymentMethod, StringComparison.OrdinalIgnoreCase))
                    return BadRequest("A refund must use the payment method of the original payment.");
            }
            else
            {
                if (!FulfillmentStatuses.IsOpen(order.FulfillmentStatus))
                    return Conflict($"Order is {order.FulfillmentStatus}; payments can no longer be collected.");
                var collectError = AdvanceOrderLedger.ValidateCollection(dto.Amount, order.TotalAmount, netPaid);
                if (collectError != null) return Conflict(collectError);
            }

            var now = BusinessDayClock.UtcNow();
            context.AdvanceOrderPayments.Add(await MapPaymentAsync(dto, now, approvedBy));
            netPaid = AdvanceOrderLedger.Round(netPaid + (isRefund ? -dto.Amount : dto.Amount));
            order.AmountPaid = netPaid;
            order.PaymentStatus = AdvanceOrderLedger.PaymentStatusFor(order.TotalAmount, netPaid, isRefund || ledger.Any(p => AdvanceOrderLedger.IsRefund(p.Kind)));
            order.UpdatedAt = now;
            AddAudit(order.AdvanceOrderId, isRefund ? "PAYMENT_REFUNDED" : "PAYMENT_COLLECTED",
                $"{dto.PaymentMethod} ₱{dto.Amount:N2} ({dto.PaymentId}){(isRefund ? $" of {dto.RefundOfPaymentId}: {dto.Reason}" : string.Empty)}",
                dto.CashierId, approvedBy, dto.TerminalId, now);
            await context.SaveChangesAsync();
            await tx.CommitAsync();

            await context.Entry(order).Collection(o => o.Payments).LoadAsync();
            return Ok(ToDto(order));
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync();
            context.ChangeTracker.Clear();
            return await ReplayPaymentAsync(dto) ?? Conflict("Payment could not be recorded due to a concurrent update. Retry to confirm.");
        }
    }

    [HttpPost("{id}/status")]
    public async Task<ActionResult<AdvanceOrderDto>> UpdateStatus(string id, [FromBody] AdvanceOrderStatusUpdateDto dto)
    {
        if (dto == null || dto.AdvanceOrderId != id || string.IsNullOrWhiteSpace(dto.FulfillmentStatus) || string.IsNullOrWhiteSpace(dto.ChangedBy))
            return BadRequest("Invalid status update payload.");
        if (!CanActForTerminal(dto.TerminalId) || !CanRecordAs(dto.ChangedBy, dto.TerminalId)) return Forbid();
        string target = dto.FulfillmentStatus.Trim().ToUpperInvariant();

        using var tx = await context.Database.BeginTransactionAsync(context.Database.IsNpgsql()
            ? System.Data.IsolationLevel.ReadCommitted
            : System.Data.IsolationLevel.Serializable);
        var order = await LockOrderAsync(context, id);
        if (order == null) return NotFound("Advance order is not synchronized yet.");
        if (!CanSeeBranch(order.BranchId)) return Forbid();
        if (order.FulfillmentStatus == target) return Ok(ToDto(order)); // idempotent replay

        decimal netPaid = AdvanceOrderLedger.NetPaid(order.Payments.Select(ToPaymentDto));
        var error = AdvanceOrderLedger.ValidateStatusChange(order.FulfillmentStatus, target, netPaid);
        if (error != null) return Conflict(error);

        string? approvedBy = null;
        var now = BusinessDayClock.UtcNow();
        if (target == FulfillmentStatuses.Cancelled)
        {
            if (string.IsNullOrWhiteSpace(dto.Reason)) return BadRequest("A cancellation reason is required.");
            approvedBy = await VerifySupervisorAsync(context, dto.SupervisorPinHash);
            if (approvedBy == null) return StatusCode(StatusCodes.Status403Forbidden, "Supervisor approval is required to cancel an advance order.");
            order.CancelledAt = dto.ChangedAt == default ? BusinessDayClock.ManilaNow() : BusinessDayClock.NormalizeLocal(dto.ChangedAt);
            order.CancelledBy = dto.ChangedBy.Trim();
            order.CancelReason = Clip(dto.Reason, 500);
        }

        string previous = order.FulfillmentStatus;
        order.FulfillmentStatus = target;
        order.UpdatedAt = now;
        AddAudit(order.AdvanceOrderId, target == FulfillmentStatuses.Cancelled ? "CANCELLED" : "STATUS_CHANGED",
            $"{previous} -> {target}{(string.IsNullOrWhiteSpace(dto.Reason) ? string.Empty : $": {dto.Reason}")}",
            dto.ChangedBy.Trim(), approvedBy, dto.TerminalId, now);
        await context.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(ToDto(order));
    }

    [HttpGet]
    public async Task<ActionResult<List<AdvanceOrderDto>>> List(
        [FromQuery] int? branchId = null,
        [FromQuery] string? search = null,
        [FromQuery] string? paymentStatus = null,
        [FromQuery] string? fulfillmentStatus = null,
        [FromQuery] bool outstandingOnly = false,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int take = 200)
    {
        var scope = ScopeBranch(branchId);
        if (scope.Forbid) return Forbid();
        branchId = scope.BranchId;
        var query = context.AdvanceOrders.AsNoTracking().Include(o => o.Payments).AsQueryable();

        if (branchId.HasValue) query = query.Where(o => o.BranchId == branchId.Value);
        string? paymentFilter = paymentStatus?.Trim().ToUpperInvariant();
        string? fulfillmentFilter = fulfillmentStatus?.Trim().ToUpperInvariant();
        if (!string.IsNullOrEmpty(paymentFilter)) query = query.Where(o => o.PaymentStatus == paymentFilter);
        if (!string.IsNullOrEmpty(fulfillmentFilter)) query = query.Where(o => o.FulfillmentStatus == fulfillmentFilter);
        if (outstandingOnly)
            query = query.Where(o => o.AmountPaid < o.TotalAmount
                && (o.FulfillmentStatus == FulfillmentStatuses.PendingFulfillment || o.FulfillmentStatus == FulfillmentStatuses.Processing || o.FulfillmentStatus == FulfillmentStatuses.ReadyForPickup));
        if (from.HasValue) query = query.Where(o => o.CreatedAt >= from.Value);
        if (to.HasValue) query = query.Where(o => o.CreatedAt < to.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            string s = search.Trim().ToLower();
            query = query.Where(o => o.ReferenceNumber.ToLower().Contains(s)
                || (o.CustomerName != null && o.CustomerName.ToLower().Contains(s))
                || (o.CustomerPhone != null && o.CustomerPhone.Contains(s)));
        }
        var orders = await query.OrderByDescending(o => o.CreatedAt).Take(Math.Clamp(take, 1, 500)).ToListAsync();
        return Ok(orders.Select(ToDto).ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<AdvanceOrderDto>> Get(string id)
    {
        var order = await context.AdvanceOrders.AsNoTracking().Include(o => o.Payments).FirstOrDefaultAsync(o => o.AdvanceOrderId == id);
        if (order == null) return NotFound();
        if (!CanSeeBranch(order.BranchId)) return Forbid();
        return Ok(ToDto(order));
    }

    /// <summary>Collection report: every payment and refund actually received, by collection date (not by sale date).</summary>
    [HttpGet("collections")]
    [Authorize(Policy = PosPermissions.TransactionHistoryPolicy)]
    public async Task<ActionResult<List<AdvanceOrderPaymentDto>>> Collections(
        [FromQuery] DateTime from, [FromQuery] DateTime to, [FromQuery] int? branchId = null, [FromQuery] int? terminalId = null)
    {
        if (to <= from) return BadRequest("Invalid date range.");
        var scope = ScopeBranch(branchId);
        if (scope.Forbid) return Forbid();
        branchId = scope.BranchId;
        var query = context.AdvanceOrderPayments.AsNoTracking().Include(p => p.AdvanceOrder)
            .Where(p => p.PaidAt >= from && p.PaidAt < to);
        if (branchId.HasValue) query = query.Where(p => p.AdvanceOrder.BranchId == branchId.Value);
        if (terminalId.HasValue) query = query.Where(p => p.TerminalId == terminalId.Value);
        var rows = await query.OrderBy(p => p.PaidAt).ToListAsync();
        return Ok(rows.Select(p =>
        {
            var dto = ToPaymentDto(p);
            dto.OrderReferenceNumber = p.AdvanceOrder.ReferenceNumber;
            dto.CustomerName = p.AdvanceOrder.CustomerName;
            dto.BranchId = p.AdvanceOrder.BranchId;
            return dto;
        }).ToList());
    }

    // ---- Fulfillment sale hooks used by OfflineSyncController.SyncTransaction (same DB transaction) ----

    public static bool UsesDeposit(OfflineTransactionSyncRequest request) =>
        (request.Payments ?? new List<OfflinePaymentDto>()).Any(p =>
            string.Equals(p.PaymentMethod?.Trim(), AdvanceOrderConstants.DepositPaymentMethod, StringComparison.OrdinalIgnoreCase));

    /// <summary>A DEPOSIT-settled sale must release exactly one open, fully paid advance order of the same total.</summary>
    public static async Task<(AdvanceOrder? Order, string? Error)> ValidateFulfillmentSaleAsync(PosDbContext db, OfflineTransactionSyncRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.AdvanceOrderId))
            return (null, "DEPOSIT payments are only valid when releasing an advance order.");
        var order = await LockOrderAsync(db, request.AdvanceOrderId);
        if (order == null) return (null, "Advance order for this sale is not synchronized yet.");
        if (order.BranchId != request.BranchId) return (null, "Advance order belongs to another branch.");
        var payments = request.Payments ?? new List<OfflinePaymentDto>();
        bool IsDeposit(OfflinePaymentDto p) => string.Equals(p.PaymentMethod?.Trim(), AdvanceOrderConstants.DepositPaymentMethod, StringComparison.OrdinalIgnoreCase);
        var error = AdvanceOrderLedger.ValidateRelease(order.FulfillmentStatus, order.TotalAmount,
            AdvanceOrderLedger.NetPaid(order.Payments.Select(ToPaymentDto)), request.TotalAmount,
            payments.Where(IsDeposit).Sum(p => p.Amount), payments.Where(p => !IsDeposit(p)).Sum(p => p.Amount));
        return error != null ? (null, $"{order.ReferenceNumber}: {error}") : (order, null);
    }

    public static void MarkFulfilled(PosDbContext db, AdvanceOrder order, OfflineTransactionSyncRequest request, long saleOrderId)
    {
        var now = BusinessDayClock.UtcNow();
        order.FulfillmentStatus = FulfillmentStatuses.Fulfilled;
        order.FulfilledAt = request.TransactionDate;
        order.FulfilledBy = request.CashierId;
        order.SaleTransactionId = request.LocalTransactionId;
        order.SaleInvoiceNumber = request.InvoiceNumber;
        order.SaleOrderId = saleOrderId;
        order.UpdatedAt = now;
        db.AdvanceOrderAuditLogs.Add(new AdvanceOrderAuditLog
        {
            AdvanceOrderId = order.AdvanceOrderId,
            Action = "FULFILLED",
            Detail = $"Released as sale {request.InvoiceNumber} ({request.LocalTransactionId})",
            PerformedBy = request.CashierId,
            TerminalId = request.TerminalId,
            CreatedAt = now
        });
    }

    // ---- helpers ----

    private static async Task<AdvanceOrder?> LockOrderAsync(PosDbContext db, string id)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"AdvanceOrders\" WHERE \"AdvanceOrderId\" = {id} FOR UPDATE");
        return await db.AdvanceOrders.Include(o => o.Payments).FirstOrDefaultAsync(o => o.AdvanceOrderId == id);
    }

    private async Task<ActionResult<AdvanceOrderDto>?> ReplayPaymentAsync(AdvanceOrderPaymentDto dto)
    {
        var existing = await context.AdvanceOrderPayments.AsNoTracking().FirstOrDefaultAsync(p => p.PaymentId == dto.PaymentId);
        if (existing == null) return null;
        if (existing.AdvanceOrderId != dto.AdvanceOrderId || existing.Amount != dto.Amount || existing.Kind != dto.Kind || existing.TerminalId != dto.TerminalId)
            return Conflict("Payment identifier already belongs to a different payment. Nothing was overwritten.");
        var order = await context.AdvanceOrders.AsNoTracking().Include(o => o.Payments).FirstAsync(o => o.AdvanceOrderId == dto.AdvanceOrderId);
        return Ok(ToDto(order));
    }

    private static string? ValidatePaymentShape(AdvanceOrderPaymentDto? p, string advanceOrderId)
    {
        if (p == null || string.IsNullOrWhiteSpace(p.PaymentId) || p.AdvanceOrderId != advanceOrderId || string.IsNullOrWhiteSpace(p.CashierId))
            return "Invalid advance order payment payload.";
        if (p.Kind != AdvanceOrderPaymentKinds.Payment && p.Kind != AdvanceOrderPaymentKinds.Refund) return "Unknown payment kind.";
        if (p.Amount <= 0m) return "Payment amount must be greater than zero.";
        if (AdvanceOrderLedger.Round(p.Amount) != p.Amount) return "Payment amount cannot have more than 2 decimal places.";
        if (string.IsNullOrWhiteSpace(p.PaymentMethod) || string.Equals(p.PaymentMethod.Trim(), AdvanceOrderConstants.DepositPaymentMethod, StringComparison.OrdinalIgnoreCase))
            return "A valid payment method is required.";
        if (p.Kind == AdvanceOrderPaymentKinds.Refund && string.IsNullOrWhiteSpace(p.RefundOfPaymentId)) return "A refund must reference the original payment.";
        return null;
    }

    private async Task<AdvanceOrderPayment> MapPaymentAsync(AdvanceOrderPaymentDto p, DateTime now, string? approvedBy)
    {
        // Client shift identity wins: an offline-opened shift's local id is not a server id.
        long? shiftId = null;
        if (!string.IsNullOrWhiteSpace(p.ClientShiftId))
            shiftId = await context.CashDrawerShifts.Where(s => s.ClientShiftId == p.ClientShiftId && s.TerminalId == p.TerminalId)
                .Select(s => (long?)s.ShiftId).FirstOrDefaultAsync();
        else if (p.ShiftId is > 0 && await context.CashDrawerShifts.AnyAsync(s => s.ShiftId == p.ShiftId && s.TerminalId == p.TerminalId))
            shiftId = p.ShiftId;
        bool isCash = string.Equals(p.PaymentMethod.Trim(), "CASH", StringComparison.OrdinalIgnoreCase);
        return new AdvanceOrderPayment
        {
            PaymentId = p.PaymentId.Trim(),
            AdvanceOrderId = p.AdvanceOrderId,
            Kind = p.Kind,
            RefundOfPaymentId = p.RefundOfPaymentId,
            Amount = p.Amount,
            TenderedAmount = isCash && p.TenderedAmount >= p.Amount ? p.TenderedAmount : p.Amount,
            ChangeAmount = isCash && p.TenderedAmount > p.Amount ? AdvanceOrderLedger.Round(p.TenderedAmount - p.Amount) : 0m,
            PaymentMethod = p.PaymentMethod.Trim().ToUpperInvariant(),
            ReferenceNumber = Clip(p.ReferenceNumber, 100),
            PaidAt = p.PaidAt == default ? BusinessDayClock.ManilaNow() : BusinessDayClock.NormalizeLocal(p.PaidAt),
            CashierId = p.CashierId.Trim(),
            TerminalId = p.TerminalId,
            ShiftId = shiftId,
            ClientShiftId = p.ClientShiftId,
            ApprovedBy = approvedBy,
            Reason = Clip(p.Reason, 255),
            ServerReceivedAtUtc = now
        };
    }

    private void AddAudit(string orderId, string action, string detail, string performedBy, string? approvedBy, int terminalId, DateTime now) =>
        context.AdvanceOrderAuditLogs.Add(new AdvanceOrderAuditLog
        {
            AdvanceOrderId = orderId,
            Action = action,
            Detail = Clip(detail, 500),
            PerformedBy = performedBy,
            ApprovedBy = approvedBy,
            TerminalId = terminalId,
            CreatedAt = now
        });

    public static async Task<string?> VerifySupervisorAsync(PosDbContext db, string? pinHash)
    {
        if (string.IsNullOrWhiteSpace(pinHash)) return null;
        var candidates = await db.Users.AsNoTracking().Where(u => u.IsActive && u.PinCode != null && u.PinCode != "").ToListAsync();
        return candidates.FirstOrDefault(u =>
            (u.Role ?? string.Empty).Trim() is var role
            && (role.Equals("Admin", StringComparison.OrdinalIgnoreCase) || role.Equals("Manager", StringComparison.OrdinalIgnoreCase)
                || role.Equals("Senior Cashier", StringComparison.OrdinalIgnoreCase) || role.Equals("SeniorCashier", StringComparison.OrdinalIgnoreCase))
            && POS.Shared.Helpers.VoidAuthorizationHelper.FixedTimeEqualsHex(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(u.PinCode!.Trim()))), pinHash))?.Username;
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return v.Length > max ? v[..max] : v;
    }

    public static AdvanceOrderPaymentDto ToPaymentDto(AdvanceOrderPayment p) => new()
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
    };

    public static AdvanceOrderDto ToDto(AdvanceOrder o)
    {
        var payments = o.Payments.OrderBy(p => p.PaidAt).Select(ToPaymentDto).ToList();
        decimal netPaid = AdvanceOrderLedger.NetPaid(payments);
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
            PaymentStatus = o.PaymentStatus,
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
            SyncStatus = "SYNCED",
            Payments = payments
        };
    }
}
