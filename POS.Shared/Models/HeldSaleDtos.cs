using System;
using System.Collections.Generic;

namespace POS.Shared.Models;

public class HeldSaleCreateDto
{
    public int BranchId { get; set; }
    public int OutletId { get; set; }
    public int TerminalId { get; set; }
    public string CashierId { get; set; } = null!;
    public string? CustomerName { get; set; }
    public string? Notes { get; set; }
    public decimal Subtotal { get; set; }
    public decimal DiscountAmount { get; set; }
    public string? DiscountCode { get; set; }
    public string? CustomerCardNumber { get; set; }
    public decimal TotalAmount { get; set; }
    public List<HeldSaleItemDto> Items { get; set; } = new();
}

public class HeldSaleDto
{
    public long HeldSaleId { get; set; }
    public int BranchId { get; set; }
    public string BranchName { get; set; } = string.Empty;
    public int OutletId { get; set; }
    public string OutletName { get; set; } = string.Empty;
    public int TerminalId { get; set; }
    public string TerminalCode { get; set; } = string.Empty;
    public string TerminalName { get; set; } = "Unknown / Legacy Terminal";
    public string CashierId { get; set; } = null!;
    public string HoldReference { get; set; } = null!;
    public string? CustomerName { get; set; }
    public string? Notes { get; set; }
    public decimal Subtotal { get; set; }
    public decimal DiscountAmount { get; set; }
    public string? DiscountCode { get; set; }
    public string? CustomerCardNumber { get; set; }
    public decimal TotalAmount { get; set; }
    public string Status { get; set; } = "HELD";
    public string? BusinessDate { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResumedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancellationReason { get; set; }
    public List<HeldSaleItemDto> Items { get; set; } = new();
}

public class HeldSaleItemDto
{
    public long HeldSaleItemId { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = null!;
    public string? ProductShortCode { get; set; }
    public decimal Quantity { get; set; }
    public decimal BasePrice { get; set; }
    public decimal LineTotal { get; set; }
    public string? PricingMethod { get; set; }
    public string? UnitOfMeasure { get; set; }
    public decimal? TargetAmount { get; set; }
    public bool IsComplimentary { get; set; } = false;
    public int? ParentProductId { get; set; }
    public bool IsKitchenItem { get; set; }
    public bool IsBarItem { get; set; }
    public string TaxName { get; set; } = "VATable";
    public string? SpecialInstructions { get; set; }
    public List<HeldSaleModifierDto> Modifiers { get; set; } = new();
}

public class HeldSaleModifierDto
{
    public long HeldSaleItemModifierId { get; set; }
    public int ModifierOptionId { get; set; }
    public int? ProductId { get; set; }
    public string? ProductName { get; set; }
    public string ModifierName { get; set; } = null!;
    public decimal AdditionalPrice { get; set; }
    public int Quantity { get; set; } = 1;

    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveQuantity => Quantity > 0 ? Quantity : 1;

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal Subtotal => AdditionalPrice * EffectiveQuantity;
}
