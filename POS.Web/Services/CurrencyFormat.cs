using System.Globalization;

namespace POS.Web.Services;

public static class CurrencyFormat
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Peso(decimal amount)
    {
        var formatted = Math.Abs(amount).ToString("N2", Invariant);
        return amount < 0m ? $"-₱{formatted}" : $"₱{formatted}";
    }

    public static string SignedPeso(decimal amount)
    {
        var formatted = Math.Abs(amount).ToString("N2", Invariant);
        if (amount > 0m) return $"+₱{formatted}";
        if (amount < 0m) return $"-₱{formatted}";
        return "₱0.00";
    }

    public static string DeductionPeso(decimal magnitude)
    {
        var abs = Math.Abs(magnitude);
        if (abs == 0m) return "₱0.00";
        return $"-₱{abs.ToString("N2", Invariant)}";
    }
}
