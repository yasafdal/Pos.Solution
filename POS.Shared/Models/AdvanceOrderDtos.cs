using System;
using System.Collections.Generic;
using POS.Shared.Constants;

namespace POS.Shared.Models;

public class AdvanceOrderDto
{
    public string AdvanceOrderId { get; set; } = string.Empty;
    public string ReferenceNumber { get; set; } = string.Empty;
    public int BranchId { get; set; }
    public int OutletId { get; set; }
    public int TerminalId { get; set; }
    public string CashierId { get; set; } = string.Empty;
    public string? CustomerName { get; set; }
    public string? CustomerPhone { get; set; }
    public string? Notes { get; set; }
    public DateTime? PickupDate { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal AmountPaid { get; set; }
    public decimal Balance { get; set; }
    public string PaymentStatus { get; set; } = PaymentStatuses.Unpaid;
    public string FulfillmentStatus { get; set; } = FulfillmentStatuses.PendingFulfillment;
    public DateTime CreatedAt { get; set; }
    public DateTime? FulfilledAt { get; set; }
    public string? FulfilledBy { get; set; }
    public string? SaleTransactionId { get; set; }
    public string? SaleInvoiceNumber { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelledBy { get; set; }
    public string? CancelReason { get; set; }
    /// <summary>Serialized <see cref="OrderCreateDto"/> cart snapshot replayed once at fulfillment.</summary>
    public string CartJson { get; set; } = string.Empty;
    /// <summary>Client-only: PENDING until the server acknowledged the order.</summary>
    public string? SyncStatus { get; set; }
    public List<AdvanceOrderPaymentDto> Payments { get; set; } = new();
}

public class AdvanceOrderPaymentDto
{
    public string PaymentId { get; set; } = string.Empty;
    public string AdvanceOrderId { get; set; } = string.Empty;
    public string Kind { get; set; } = AdvanceOrderPaymentKinds.Payment;
    public string? RefundOfPaymentId { get; set; }
    public decimal Amount { get; set; }
    public decimal TenderedAmount { get; set; }
    public decimal ChangeAmount { get; set; }
    public string PaymentMethod { get; set; } = "CASH";
    public string? ReferenceNumber { get; set; }
    public DateTime PaidAt { get; set; }
    public string CashierId { get; set; } = string.Empty;
    public int TerminalId { get; set; }
    public long? ShiftId { get; set; }
    public string? ClientShiftId { get; set; }
    public string? ApprovedBy { get; set; }
    /// <summary>Request-only proof of supervisor approval for refunds; never returned by the server.</summary>
    public string? SupervisorPinHash { get; set; }
    public string? Reason { get; set; }
    public string? SyncStatus { get; set; }
    // Report-only context
    public string? OrderReferenceNumber { get; set; }
    public string? CustomerName { get; set; }
    public int BranchId { get; set; }
}

public class AdvanceOrderStatusUpdateDto
{
    public string AdvanceOrderId { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string ChangedBy { get; set; } = string.Empty;
    public string? SupervisorPinHash { get; set; }
    public int TerminalId { get; set; }
    public DateTime ChangedAt { get; set; }
}
