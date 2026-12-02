using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace POS.Shared.Models;

public class ModifierOptionDto
{
    public int ModifierOptionId { get; set; }
    public int ModifierGroupId { get; set; }
    public int? ProductId { get; set; }
    public string? ProductName { get; set; }
    [Required, StringLength(100)]
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int Quantity { get; set; } = 1;
    public int DisplayOrder { get; set; }
    public bool IsActive { get; set; } = true;

    [JsonIgnore]
    public int EffectiveQuantity => Quantity > 0 ? Quantity : 1;

    [JsonIgnore]
    public decimal Subtotal => Price * EffectiveQuantity;
}
