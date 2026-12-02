using System;
using System.Collections.Generic;
using System.Linq;
using POS.Shared.Models;

namespace POS.Client.Services;

/// <summary>
/// Manages manual complimentary inclusion and paid add-on selections for the Product by Weight modal.
/// Never auto-selects options; calculates complimentary sets from purchase amount and trims excess on decrease.
/// </summary>
public sealed class WeightModalSelectionState
{
    public sealed record FilteredModifierGroup(ProductModifierGroupDto Group, IReadOnlyList<ModifierOptionDto> Options);

    public sealed record WeightCartSelectionResult(
        IReadOnlyList<CartItem> ComplimentaryItems,
        IReadOnlyList<ModifierOptionDto> UnlinkedComplimentaryModifiers,
        IReadOnlyList<(ProductDto Product, int Quantity)> LinkedPaidAddonItems,
        IReadOnlyList<ModifierOptionDto> UnlinkedPaidModifiers);

    private readonly Dictionary<int, Dictionary<int, int>> _complimentaryQuantities = new();
    private readonly Dictionary<int, List<int>> _complimentarySelectionHistory = new();
    private readonly Dictionary<int, Dictionary<int, int>> _paidQuantities = new();

    private List<FilteredModifierGroup> _complimentaryGroups = new();
    private List<FilteredModifierGroup> _paidGroups = new();

    public ProductDto? Product { get; private set; }
    public int AvailableSets { get; private set; }

    public IReadOnlyList<FilteredModifierGroup> ComplimentaryGroups => _complimentaryGroups;
    public IReadOnlyList<FilteredModifierGroup> PaidGroups => _paidGroups;

    public static int CalculateAvailableSets(decimal purchaseAmount, decimal pricePerKg) =>
        pricePerKg > 0m && purchaseAmount > 0m
            ? (int)decimal.Floor(purchaseAmount / pricePerKg)
            : 0;

    public void Reset(ProductDto? product, IEnumerable<ProductModifierGroupDto>? groups, decimal initialPurchaseAmount = 0m)
    {
        Product = product;
        _complimentaryQuantities.Clear();
        _complimentarySelectionHistory.Clear();
        _paidQuantities.Clear();
        _complimentaryGroups = new List<FilteredModifierGroup>();
        _paidGroups = new List<FilteredModifierGroup>();

        if (groups != null)
        {
            foreach (var grp in groups)
            {
                if (grp == null) continue;
                var activeOrdered = (grp.Options ?? Enumerable.Empty<ModifierOptionDto>())
                    .Where(o => o.IsActive)
                    .OrderBy(o => o.DisplayOrder)
                    .ThenBy(o => o.ModifierOptionId)
                    .ToList();

                var compOpts = activeOrdered.Where(o => o.Price <= 0m).ToList();
                if (compOpts.Count > 0)
                {
                    _complimentaryGroups.Add(new FilteredModifierGroup(grp, compOpts));
                }

                var paidOpts = activeOrdered.Where(o => o.Price > 0m).ToList();
                if (paidOpts.Count > 0)
                {
                    _paidGroups.Add(new FilteredModifierGroup(grp, paidOpts));
                }
            }
        }

        // Start with zero complimentary and paid selections; compute initial eligibility.
        AvailableSets = CalculateAvailableSets(initialPurchaseAmount, product?.Price ?? 0m);
    }

    public void UpdatePurchaseAmount(decimal purchaseAmount)
    {
        AvailableSets = CalculateAvailableSets(purchaseAmount, Product?.Price ?? 0m);
        TrimExcessComplimentarySelections();
    }

    public static int GetComplimentaryGroupBaseMax(ProductModifierGroupDto group) =>
        group.MaxSelections > 0 ? group.MaxSelections : 1;

    public int GetComplimentaryGroupMaxAllowed(int groupId)
    {
        if (AvailableSets <= 0) return 0;
        var entry = _complimentaryGroups.FirstOrDefault(g => g.Group.ModifierGroupId == groupId);
        if (entry == null) return 0;
        return AvailableSets * GetComplimentaryGroupBaseMax(entry.Group);
    }

    public int GetComplimentaryGroupSelectedCount(int groupId) =>
        _complimentaryQuantities.TryGetValue(groupId, out var map)
            ? map.Values.Where(v => v > 0).Sum()
            : 0;

    public int TotalComplimentarySelected =>
        _complimentaryGroups.Sum(g => GetComplimentaryGroupSelectedCount(g.Group.ModifierGroupId));

    public int TotalComplimentaryAllowed =>
        _complimentaryGroups.Sum(g => GetComplimentaryGroupMaxAllowed(g.Group.ModifierGroupId));

    public int GetComplimentaryOptionQuantity(int groupId, int optionId) =>
        _complimentaryQuantities.TryGetValue(groupId, out var map) && map.TryGetValue(optionId, out var qty) && qty > 0
            ? qty
            : 0;

    public bool CanIncrementComplimentaryOption(int groupId, int optionId)
    {
        if (AvailableSets <= 0) return false;
        var entry = _complimentaryGroups.FirstOrDefault(g => g.Group.ModifierGroupId == groupId);
        if (entry == null || !entry.Options.Any(o => o.ModifierOptionId == optionId)) return false;
        return GetComplimentaryGroupSelectedCount(groupId) < GetComplimentaryGroupMaxAllowed(groupId);
    }

    public bool ToggleComplimentaryOption(int groupId, int optionId)
    {
        if (AvailableSets <= 0) return false;
        int current = GetComplimentaryOptionQuantity(groupId, optionId);
        int maxAllowed = GetComplimentaryGroupMaxAllowed(groupId);

        if (current > 0)
        {
            if (maxAllowed == 1)
            {
                return AdjustComplimentaryOption(groupId, optionId, -current);
            }
            return false;
        }

        return AdjustComplimentaryOption(groupId, optionId, 1);
    }

    public bool AdjustComplimentaryOption(int groupId, int optionId, int delta)
    {
        if (delta == 0) return false;
        var entry = _complimentaryGroups.FirstOrDefault(g => g.Group.ModifierGroupId == groupId);
        if (entry == null || !entry.Options.Any(o => o.ModifierOptionId == optionId)) return false;

        if (!_complimentaryQuantities.TryGetValue(groupId, out var map))
        {
            map = new Dictionary<int, int>();
            _complimentaryQuantities[groupId] = map;
        }
        if (!_complimentarySelectionHistory.TryGetValue(groupId, out var history))
        {
            history = new List<int>();
            _complimentarySelectionHistory[groupId] = history;
        }

        int current = map.TryGetValue(optionId, out var c) ? c : 0;
        if (delta > 0)
        {
            if (AvailableSets <= 0) return false;
            int maxAllowed = GetComplimentaryGroupMaxAllowed(groupId);
            int groupTotal = map.Values.Where(v => v > 0).Sum();
            int allowedAdd = Math.Min(delta, maxAllowed - groupTotal);
            if (allowedAdd <= 0) return false;

            map[optionId] = current + allowedAdd;
            for (int i = 0; i < allowedAdd; i++)
                history.Add(optionId);
            return true;
        }
        else
        {
            if (current <= 0) return false;
            int removeCount = Math.Min(current, -delta);
            int next = current - removeCount;
            if (next <= 0)
                map.Remove(optionId);
            else
                map[optionId] = next;

            for (int i = 0; i < removeCount; i++)
            {
                int lastIdx = history.LastIndexOf(optionId);
                if (lastIdx >= 0) history.RemoveAt(lastIdx);
            }
            return true;
        }
    }

    public int GetPaidOptionQuantity(int groupId, int optionId) =>
        _paidQuantities.TryGetValue(groupId, out var map) && map.TryGetValue(optionId, out var qty) && qty > 0
            ? qty
            : 0;

    public int GetPaidGroupSelectedCount(int groupId) =>
        _paidQuantities.TryGetValue(groupId, out var map)
            ? map.Values.Where(v => v > 0).Sum()
            : 0;

    public bool CanIncrementPaidOption(int groupId, int optionId)
    {
        var entry = _paidGroups.FirstOrDefault(g => g.Group.ModifierGroupId == groupId);
        if (entry == null || !entry.Options.Any(o => o.ModifierOptionId == optionId)) return false;
        if (entry.Group.MaxSelections > 0 && GetPaidGroupSelectedCount(groupId) >= entry.Group.MaxSelections)
            return false;
        return true;
    }

    public bool AdjustPaidOption(int groupId, int optionId, int delta)
    {
        if (delta == 0) return false;
        var entry = _paidGroups.FirstOrDefault(g => g.Group.ModifierGroupId == groupId);
        if (entry == null || !entry.Options.Any(o => o.ModifierOptionId == optionId)) return false;

        if (!_paidQuantities.TryGetValue(groupId, out var map))
        {
            map = new Dictionary<int, int>();
            _paidQuantities[groupId] = map;
        }

        int current = map.TryGetValue(optionId, out var c) ? c : 0;
        if (delta > 0)
        {
            int allowedAdd = delta;
            if (entry.Group.MaxSelections > 0)
            {
                int remaining = entry.Group.MaxSelections - GetPaidGroupSelectedCount(groupId);
                allowedAdd = Math.Min(delta, remaining);
            }
            if (allowedAdd <= 0) return false;
            map[optionId] = current + allowedAdd;
            return true;
        }
        else
        {
            if (current <= 0) return false;
            int next = current + delta;
            if (next <= 0)
                map.Remove(optionId);
            else
                map[optionId] = next;
            return true;
        }
    }

    public decimal PaidAddonsTotal
    {
        get
        {
            decimal sum = 0m;
            foreach (var entry in _paidGroups)
            {
                if (!_paidQuantities.TryGetValue(entry.Group.ModifierGroupId, out var map)) continue;
                foreach (var opt in entry.Options)
                {
                    if (map.TryGetValue(opt.ModifierOptionId, out var qty) && qty > 0)
                        sum += opt.Price * qty;
                }
            }
            return sum;
        }
    }

    public WeightCartSelectionResult BuildCartSelections(IReadOnlyList<ProductDto>? catalogProducts = null)
    {
        TrimExcessComplimentarySelections();

        var compItems = new List<CartItem>();
        var unlinkedCompMods = new List<ModifierOptionDto>();
        var linkedPaidItems = new List<(ProductDto Product, int Quantity)>();
        var unlinkedPaidMods = new List<ModifierOptionDto>();

        if (Product != null && AvailableSets > 0)
        {
            foreach (var entry in _complimentaryGroups)
            {
                if (!_complimentaryQuantities.TryGetValue(entry.Group.ModifierGroupId, out var map)) continue;
                foreach (var opt in entry.Options)
                {
                    if (!map.TryGetValue(opt.ModifierOptionId, out var qty) || qty <= 0) continue;

                    if (opt.ProductId.HasValue && opt.ProductId.Value > 0)
                    {
                        var linkedProd = catalogProducts?.FirstOrDefault(p => p.ProductId == opt.ProductId.Value);
                        compItems.Add(new CartItem
                        {
                            ProductId = opt.ProductId.Value,
                            ProductName = linkedProd?.Name ?? opt.ProductName ?? opt.Name,
                            ProductShortCode = linkedProd?.ShortCode,
                            BasePrice = 0.00m,
                            Quantity = qty,
                            IsComplimentary = true,
                            ParentProductId = Product.ProductId,
                            UnitOfMeasure = linkedProd?.UnitOfMeasure,
                            IsKitchenItem = linkedProd?.IsKitchenItem ?? true,
                            IsBarItem = linkedProd?.IsBarItem ?? false,
                            TaxName = linkedProd?.TaxName ?? "VATable"
                        });
                    }
                    else
                    {
                        var optionName = opt.Name ?? string.Empty;
                        if (optionName.Length > 100)
                            optionName = optionName[..100];

                        unlinkedCompMods.Add(new ModifierOptionDto
                        {
                            ModifierOptionId = opt.ModifierOptionId,
                            ModifierGroupId = opt.ModifierGroupId,
                            ProductId = null,
                            Name = optionName,
                            Price = 0m,
                            Quantity = qty,
                            DisplayOrder = opt.DisplayOrder,
                            IsActive = true
                        });
                    }
                }
            }
        }

        foreach (var entry in _paidGroups)
        {
            if (!_paidQuantities.TryGetValue(entry.Group.ModifierGroupId, out var map)) continue;
            foreach (var opt in entry.Options)
            {
                if (!map.TryGetValue(opt.ModifierOptionId, out var qty) || qty <= 0) continue;

                if (opt.ProductId.HasValue && opt.ProductId.Value > 0)
                {
                    var linkedProd = catalogProducts?.FirstOrDefault(p => p.ProductId == opt.ProductId.Value);
                    var paidProdDto = new ProductDto
                    {
                        ProductId = opt.ProductId.Value,
                        CategoryId = linkedProd?.CategoryId ?? 0,
                        CategoryName = linkedProd?.CategoryName,
                        Name = linkedProd?.Name ?? opt.ProductName ?? opt.Name,
                        ShortCode = linkedProd?.ShortCode,
                        Price = opt.Price,
                        PricingMethod = POS.Shared.Constants.PricingMethods.Fixed,
                        UnitOfMeasure = linkedProd?.UnitOfMeasure,
                        TaxName = linkedProd?.TaxName ?? "VATable",
                        IsKitchenItem = linkedProd?.IsKitchenItem ?? true,
                        IsBarItem = linkedProd?.IsBarItem ?? false,
                        IsActive = true
                    };
                    linkedPaidItems.Add((paidProdDto, qty));
                }
                else
                {
                    var optionName = opt.Name ?? string.Empty;
                    if (optionName.Length > 100)
                        optionName = optionName[..100];

                    unlinkedPaidMods.Add(new ModifierOptionDto
                    {
                        ModifierOptionId = opt.ModifierOptionId,
                        ModifierGroupId = opt.ModifierGroupId,
                        ProductId = null,
                        Name = optionName,
                        Price = opt.Price,
                        Quantity = qty,
                        DisplayOrder = opt.DisplayOrder,
                        IsActive = true
                    });
                }
            }
        }

        return new WeightCartSelectionResult(compItems, unlinkedCompMods, linkedPaidItems, unlinkedPaidMods);
    }

    private void TrimExcessComplimentarySelections()
    {
        if (AvailableSets <= 0)
        {
            _complimentaryQuantities.Clear();
            _complimentarySelectionHistory.Clear();
            return;
        }

        foreach (var entry in _complimentaryGroups)
        {
            int groupId = entry.Group.ModifierGroupId;
            if (!_complimentaryQuantities.TryGetValue(groupId, out var map) || map.Count == 0) continue;

            int maxAllowed = GetComplimentaryGroupMaxAllowed(groupId);
            int currentTotal = map.Values.Where(v => v > 0).Sum();
            if (currentTotal <= maxAllowed) continue;

            int excess = currentTotal - maxAllowed;
            if (_complimentarySelectionHistory.TryGetValue(groupId, out var history))
            {
                while (excess > 0 && history.Count > 0)
                {
                    int lastOptId = history[^1];
                    history.RemoveAt(history.Count - 1);
                    if (map.TryGetValue(lastOptId, out var q) && q > 0)
                    {
                        if (q <= 1) map.Remove(lastOptId);
                        else map[lastOptId] = q - 1;
                        excess--;
                    }
                }
            }

            if (excess > 0)
            {
                foreach (var opt in entry.Options.Reverse())
                {
                    if (excess <= 0) break;
                    if (!map.TryGetValue(opt.ModifierOptionId, out var q) || q <= 0) continue;
                    int remove = Math.Min(q, excess);
                    if (q - remove <= 0) map.Remove(opt.ModifierOptionId);
                    else map[opt.ModifierOptionId] = q - remove;
                    excess -= remove;
                }
            }
        }
    }
}
