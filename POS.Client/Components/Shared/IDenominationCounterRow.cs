namespace POS.Client.Components.Shared;

public interface IDenominationCounterRow
{
    string Type { get; }
    decimal Denomination { get; }
    string Label { get; }
    int Quantity { get; }
    string RawQuantity { get; }
    bool HasError { get; }
    decimal Subtotal { get; }
}
