using System;
using System.Collections.Generic;
using POS.Shared.Constants;
using POS.Shared.Services;

namespace POS.Shared.Models;

public class PreparationTicketDto
{
    public string Station { get; set; } = "KITCHEN"; // "KITCHEN" or "BAR"
    public string Title => Station == "BAR" ? "BAR PREPARATION TICKET" : "KITCHEN PREPARATION TICKET";
    public long OrderId { get; set; }
    public string OrderNumber { get; set; } = string.Empty;
    public string? InvoiceNumber { get; set; }
    public string? OrderType { get; set; }
    public string? TableNumber { get; set; }
    public int? HeadCount { get; set; }
    public string CashierId { get; set; } = string.Empty;
    public string TerminalName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string? Notes { get; set; }
    public string? AssignedPrinterName { get; set; }
    public List<PreparationTicketItemDto> Items { get; set; } = new();
}

public class PreparationTicketItemDto
{
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string? ProductShortCode { get; set; }
    public decimal Quantity { get; set; }
    public decimal LineTotal { get; set; }
    public string? PricingMethod { get; set; }
    public string? UnitOfMeasure { get; set; }
    public decimal? TargetAmount { get; set; }
    public bool IsComplimentary { get; set; }
    public string? SpecialInstructions { get; set; }
    public List<string> Modifiers { get; set; } = new();

    public bool IsWeightBased =>
        !IsComplimentary && (
            PricingMethods.IsWeightBased(PricingMethod) ||
            (string.IsNullOrWhiteSpace(PricingMethod) && (TargetAmount is > 0m || Quantity != decimal.Truncate(Quantity))));

    public bool IsByAmount => IsWeightBased && TargetAmount is > 0m;

    public string FormatKitchenQuantity() =>
        IsWeightBased ? "1" : CartItem.FormatQuantity(Quantity);

    public string FormatKitchenDetails()
    {
        if (IsWeightBased)
        {
            if (IsByAmount)
                return ReceiptPresentationHelper.FormatMoney(TargetAmount!.Value, "Php");

            var unit = string.IsNullOrWhiteSpace(UnitOfMeasure) ? "kg" : UnitOfMeasure.Trim();
            return $"{CartItem.FormatQuantity(Quantity)}{unit}";
        }

        return !IsComplimentary && LineTotal > 0m
            ? ReceiptPresentationHelper.FormatMoney(LineTotal, "Php")
            : string.Empty;
    }
}
