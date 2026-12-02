using POS.Shared.Constants;

namespace POS.Api.Models;

/// <summary>
/// One business day per outlet. BusinessDate is the 04:00 Asia/Manila business date (BusinessDayClock) and never changes;
/// transactions are attributed to it by their own timestamps, so no transaction row references this table.
/// </summary>
public class OutletBusinessDay
{
    public long BusinessDayId { get; set; }
    public int OutletId { get; set; }
    public int BranchId { get; set; }
    public DateOnly BusinessDate { get; set; }
    public string Status { get; set; } = BusinessDayStatuses.Open;
    public DateTime OpenedAtUtc { get; set; }
    public DateTime? PendingCloseAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    public string? ClosedBy { get; set; }
    public string? CloseExceptionReason { get; set; }
    public string? CloseSummaryJson { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Append-only lifecycle audit (OPENED, PENDING_CLOSE, CLOSED).</summary>
public class OutletBusinessDayAuditLog
{
    public long AuditId { get; set; }
    public long BusinessDayId { get; set; }
    public int OutletId { get; set; }
    public DateOnly BusinessDate { get; set; }
    public string Action { get; set; } = "";
    public string PerformedBy { get; set; } = "";
    public string? Detail { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Latest outbox state self-reported by a terminal; ReportedAtUtc is the server receive time.</summary>
public class TerminalSyncStatus
{
    public int TerminalId { get; set; }
    public int UnsyncedCount { get; set; }
    public int FailedCount { get; set; }
    public DateTime? OldestUnsyncedAtUtc { get; set; }
    public DateTime ReportedAtUtc { get; set; }
}
