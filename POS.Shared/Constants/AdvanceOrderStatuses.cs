namespace POS.Shared.Constants;

/// <summary>Fulfillment lifecycle of an advance (made-to-order) order. Independent from payment status.</summary>
public static class FulfillmentStatuses
{
    public const string PendingFulfillment = "PENDING_FULFILLMENT";
    public const string Processing = "PROCESSING";
    public const string ReadyForPickup = "READY_FOR_PICKUP";
    public const string Fulfilled = "FULFILLED";
    public const string Cancelled = "CANCELLED";

    public static readonly string[] All = { PendingFulfillment, Processing, ReadyForPickup, Fulfilled, Cancelled };

    public static bool IsOpen(string? status) => status is PendingFulfillment or Processing or ReadyForPickup;
}

public static class AdvanceOrderPaymentKinds
{
    public const string Payment = "PAYMENT";
    public const string Refund = "REFUND";
}

public static class AdvanceOrderConstants
{
    /// <summary>Payment method of the single sale created at fulfillment; it applies deposits already collected.</summary>
    public const string DepositPaymentMethod = "DEPOSIT";
    public const string DepositCashMovementCategory = "Customer Deposit";
    public const string DepositRefundCashMovementCategory = "Customer Deposit Refund";
    /// <summary>Client sync status of a ledger entry the server permanently rejected; it never counts toward the balance.</summary>
    public const string ConflictSyncStatus = "CONFLICT";
}
