namespace POS.Shared.Constants;

/// <summary>Outlet business-day lifecycle. Rollover only ever moves OPEN to PENDING_CLOSE; only an explicit Close Day sets CLOSED.</summary>
public static class BusinessDayStatuses
{
    public const string Open = "OPEN";
    public const string PendingClose = "PENDING_CLOSE";
    public const string Closed = "CLOSED";
}
