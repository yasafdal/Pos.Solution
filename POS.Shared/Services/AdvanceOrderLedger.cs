using System;
using System.Collections.Generic;
using System.Linq;
using POS.Shared.Constants;
using POS.Shared.Models;

namespace POS.Shared.Services;

/// <summary>
/// Single source of truth for advance-order money rules, shared by client and server.
/// Payments are an append-only ledger: refunds are new entries, nothing is overwritten.
/// </summary>
public static class AdvanceOrderLedger
{
    public const decimal Tolerance = 0.005m;

    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    public static bool IsRefund(string? kind) => string.Equals(kind, AdvanceOrderPaymentKinds.Refund, StringComparison.OrdinalIgnoreCase);

    public static decimal NetPaid(IEnumerable<AdvanceOrderPaymentDto> entries) =>
        Round(entries.Sum(e => IsRefund(e.Kind) ? -e.Amount : e.Amount));

    public static decimal Balance(decimal total, decimal netPaid) => Math.Max(0m, Round(total - netPaid));

    public static decimal RefundedAgainst(IEnumerable<AdvanceOrderPaymentDto> entries, string paymentId) =>
        Round(entries.Where(e => IsRefund(e.Kind) && e.RefundOfPaymentId == paymentId).Sum(e => e.Amount));

    public static string PaymentStatusFor(decimal total, decimal netPaid, bool hadRefunds)
    {
        if (netPaid <= Tolerance) return hadRefunds ? PaymentStatuses.Refunded : PaymentStatuses.Unpaid;
        return netPaid >= total - Tolerance ? PaymentStatuses.Paid : PaymentStatuses.PartiallyPaid;
    }

    public static string PaymentStatusFor(decimal total, IReadOnlyCollection<AdvanceOrderPaymentDto> entries) =>
        PaymentStatusFor(total, NetPaid(entries), entries.Any(e => IsRefund(e.Kind)));

    /// <summary>Validates a downpayment or a later collection against the current balance.</summary>
    public static string? ValidateCollection(decimal amount, decimal total, decimal netPaid)
    {
        if (total <= 0m) return "Order total must be greater than zero.";
        if (amount <= 0m) return "Payment amount must be greater than zero.";
        if (Round(amount) != amount) return "Payment amount cannot have more than 2 decimal places.";
        decimal balance = Balance(total, netPaid);
        if (balance <= 0m) return "This order is already fully paid.";
        if (amount > balance + Tolerance) return $"Payment (₱{amount:N2}) exceeds the remaining balance (₱{balance:N2}).";
        return null;
    }

    public static string? ValidateRefund(decimal amount, AdvanceOrderPaymentDto? original, decimal alreadyRefunded)
    {
        if (original == null || IsRefund(original.Kind)) return "Only a collected payment can be refunded.";
        if (amount <= 0m) return "Refund amount must be greater than zero.";
        if (Round(amount) != amount) return "Refund amount cannot have more than 2 decimal places.";
        decimal refundable = Round(original.Amount - alreadyRefunded);
        if (amount > refundable + Tolerance) return $"Refund (₱{amount:N2}) exceeds the refundable amount of this payment (₱{refundable:N2}).";
        return null;
    }

    /// <summary>
    /// The release (fulfillment) sale must be the only sale of the order: open, fully paid, same total,
    /// and settled exactly by the deposits already collected.
    /// </summary>
    public static string? ValidateRelease(string fulfillmentStatus, decimal total, decimal netPaid, decimal saleTotal, decimal depositApplied, decimal otherTenders)
    {
        if (fulfillmentStatus == FulfillmentStatuses.Fulfilled) return "This advance order was already released as a sale.";
        if (!FulfillmentStatuses.IsOpen(fulfillmentStatus)) return $"Advance order is {fulfillmentStatus}.";
        decimal balance = Balance(total, netPaid);
        if (balance > 0m) return $"Collect the remaining balance of ₱{balance:N2} before releasing the order.";
        if (Math.Abs(saleTotal - total) > 0.01m)
            return $"Sale total (₱{saleTotal:N2}) does not match the advance order total (₱{total:N2}). Prices or discounts changed since the order was taken.";
        if (otherTenders > 0m || Math.Abs(depositApplied - netPaid) > 0.01m)
            return "The release sale must be settled exactly by the collected deposits.";
        return null;
    }

    /// <summary>FULFILLED is only reached through the fulfillment sale; terminal states never change.</summary>
    public static string? ValidateStatusChange(string currentStatus, string targetStatus, decimal netPaid)
    {
        if (!FulfillmentStatuses.IsOpen(currentStatus)) return $"Order is already {currentStatus}.";
        if (targetStatus == FulfillmentStatuses.Fulfilled) return "Release the order through checkout to mark it fulfilled.";
        if (!FulfillmentStatuses.All.Contains(targetStatus)) return $"Unknown fulfillment status '{targetStatus}'.";
        if (targetStatus == FulfillmentStatuses.Cancelled && netPaid > Tolerance)
            return $"Refund the collected ₱{netPaid:N2} before cancelling this order.";
        return null;
    }
}
