using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace POS.Api.Models;

/// <summary>
/// Made-to-order / downpayment order. It is NOT a sale: the single sale (Order + invoice) is created
/// once at fulfillment and settled with a DEPOSIT payment that applies the collections recorded here.
/// </summary>
public class AdvanceOrder
{
    [Key, MaxLength(100)] public string AdvanceOrderId { get; set; } = null!;
    [Required, MaxLength(40)] public string ReferenceNumber { get; set; } = null!;
    public int BranchId { get; set; }
    public int OutletId { get; set; }
    public int TerminalId { get; set; }
    [Required, MaxLength(450)] public string CashierId { get; set; } = null!;
    [MaxLength(200)] public string? CustomerName { get; set; }
    [MaxLength(50)] public string? CustomerPhone { get; set; }
    [MaxLength(500)] public string? Notes { get; set; }
    public DateTime? PickupDate { get; set; }
    public decimal TotalAmount { get; set; }
    public decimal AmountPaid { get; set; }
    [Required, MaxLength(20)] public string PaymentStatus { get; set; } = null!;
    [Required, MaxLength(30)] public string FulfillmentStatus { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime ServerReceivedAtUtc { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? FulfilledAt { get; set; }
    [MaxLength(450)] public string? FulfilledBy { get; set; }
    [MaxLength(100)] public string? SaleTransactionId { get; set; }
    [MaxLength(50)] public string? SaleInvoiceNumber { get; set; }
    public long? SaleOrderId { get; set; }
    public DateTime? CancelledAt { get; set; }
    [MaxLength(450)] public string? CancelledBy { get; set; }
    [MaxLength(500)] public string? CancelReason { get; set; }
    [Required] public string CartJson { get; set; } = null!;

    public virtual ICollection<AdvanceOrderPayment> Payments { get; set; } = new List<AdvanceOrderPayment>();
}

/// <summary>Append-only collection ledger entry (payment or refund). Never updated or deleted.</summary>
public class AdvanceOrderPayment
{
    [Key, MaxLength(100)] public string PaymentId { get; set; } = null!;
    [Required, MaxLength(100)] public string AdvanceOrderId { get; set; } = null!;
    [Required, MaxLength(10)] public string Kind { get; set; } = null!;
    [MaxLength(100)] public string? RefundOfPaymentId { get; set; }
    public decimal Amount { get; set; }
    public decimal TenderedAmount { get; set; }
    public decimal ChangeAmount { get; set; }
    [Required, MaxLength(30)] public string PaymentMethod { get; set; } = null!;
    [MaxLength(100)] public string? ReferenceNumber { get; set; }
    public DateTime PaidAt { get; set; }
    [Required, MaxLength(450)] public string CashierId { get; set; } = null!;
    public int TerminalId { get; set; }
    public long? ShiftId { get; set; }
    [MaxLength(100)] public string? ClientShiftId { get; set; }
    [MaxLength(450)] public string? ApprovedBy { get; set; }
    [MaxLength(255)] public string? Reason { get; set; }
    public DateTime ServerReceivedAtUtc { get; set; }

    public virtual AdvanceOrder AdvanceOrder { get; set; } = null!;
}

public class AdvanceOrderAuditLog
{
    [Key] public long AuditId { get; set; }
    [Required, MaxLength(100)] public string AdvanceOrderId { get; set; } = null!;
    [Required, MaxLength(40)] public string Action { get; set; } = null!;
    [MaxLength(500)] public string? Detail { get; set; }
    [Required, MaxLength(450)] public string PerformedBy { get; set; } = null!;
    [MaxLength(450)] public string? ApprovedBy { get; set; }
    public int TerminalId { get; set; }
    public DateTime CreatedAt { get; set; }
}
