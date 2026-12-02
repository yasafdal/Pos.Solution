using System.Text.Json.Serialization;

namespace POS.Shared.Models;

public class OrderItemModifierResponseDto
{
    public long OrderItemModifierId { get; set; }
    public int ModifierOptionId { get; set; }
    public int? ProductId { get; set; }
    public string? ProductName { get; set; }
    public string ModifierName { get; set; } = null!;
    public decimal AdditionalPrice { get; set; }
    public int Quantity { get; set; } = 1;

    [JsonIgnore]
    public int EffectiveQuantity => Quantity > 0 ? Quantity : 1;

    [JsonIgnore]
    public decimal Subtotal => AdditionalPrice * EffectiveQuantity;
}
