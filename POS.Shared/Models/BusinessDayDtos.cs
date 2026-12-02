using System;
using System.Collections.Generic;

namespace POS.Shared.Models;

public sealed class BusinessDayDto
{
    public long BusinessDayId { get; set; }
    public int OutletId { get; set; }
    public string OutletName { get; set; } = "";
    public int BranchId { get; set; }
    public string BranchName { get; set; } = "";
    public DateOnly BusinessDate { get; set; }
    public string Status { get; set; } = "";
    public DateTime OpenedAtUtc { get; set; }
    public DateTime? PendingCloseAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
    public string? ClosedBy { get; set; }
    public string? CloseExceptionReason { get; set; }
}

public sealed class BusinessDayTerminalStatusDto
{
    public int TerminalId { get; set; }
    public string TerminalCode { get; set; } = "";
    public string TerminalName { get; set; } = "";
    public bool IsActive { get; set; }
    public bool ZReadingRequired { get; set; }
    public bool HasZReading { get; set; }
    public long? ZNumber { get; set; }
    public DateTime? ZGeneratedAt { get; set; }
    public string? ZGeneratedBy { get; set; }
    /// <summary>True when figures come from an unsaved preview of the Z-Reading calculation, not a finalized Z-Reading.</summary>
    public bool FiguresProvisional { get; set; }
    public bool HasActivity { get; set; }
    public decimal GrossSales { get; set; }
    public decimal NetSales { get; set; }
    public int SaleCount { get; set; }
    public List<string> ZReadinessBlockers { get; set; } = [];
    public int OpenShiftCount { get; set; }
    public int ActiveCashierSessions { get; set; }
    // Terminal-reported (self-declared) outbox state; never treated as proof of completeness.
    public int? ReportedUnsyncedCount { get; set; }
    public int? ReportedFailedCount { get; set; }
    public DateTime? ReportedOldestUnsyncedAtUtc { get; set; }
    public DateTime? SyncReportedAtUtc { get; set; }
    public bool SyncReportStale { get; set; }
}

public sealed class BusinessDayPaymentTotalDto
{
    public string PaymentMethod { get; set; } = "";
    public int PaymentCount { get; set; }
    public decimal Collections { get; set; }
    public decimal Refunds { get; set; }
    public decimal NetCollections { get; set; }
}

public sealed class BusinessDayOpenShiftDto
{
    public int TerminalId { get; set; }
    public string TerminalCode { get; set; } = "";
    public long ShiftId { get; set; }
    public string CashierId { get; set; } = "";
    public DateTime OpenedAt { get; set; }
}

public sealed class BusinessDayCashDiscrepancyDto
{
    public int TerminalId { get; set; }
    public string TerminalCode { get; set; } = "";
    public long ShiftId { get; set; }
    public string CashierId { get; set; } = "";
    public decimal ExpectedBalance { get; set; }
    public decimal? ActualCountedBalance { get; set; }
    public decimal Discrepancy { get; set; }
}

public sealed class BusinessDayDashboardDto
{
    public BusinessDayDto Day { get; set; } = new();
    public DateTime PeriodStartUtc { get; set; }
    public DateTime PeriodEndUtc { get; set; }
    public int TerminalCount { get; set; }
    public int ActiveTerminalCount { get; set; }
    public int ZReadingsCompleted { get; set; }
    public int ZReadingsMissing { get; set; }
    public int OpenShiftCount { get; set; }
    public int ActiveCashierSessionCount { get; set; }
    public int ReportedUnsyncedTotal { get; set; }
    public decimal GrossSales { get; set; }
    public decimal Discounts { get; set; }
    public decimal Returns { get; set; }
    public decimal Voids { get; set; }
    public decimal Refunds { get; set; }
    public decimal NetSales { get; set; }
    public int SaleCount { get; set; }
    public int ReturnCount { get; set; }
    public int VoidCount { get; set; }
    public bool TotalsProvisional { get; set; }
    public List<BusinessDayPaymentTotalDto> Payments { get; set; } = [];
    public List<BusinessDayTerminalStatusDto> Terminals { get; set; } = [];
    public List<BusinessDayOpenShiftDto> OpenShifts { get; set; } = [];
    public List<BusinessDayCashDiscrepancyDto> CashDiscrepancies { get; set; } = [];
    /// <summary>Conditions that can never be overridden.</summary>
    public List<string> Blockers { get; set; } = [];
    /// <summary>Conditions an authorized user may accept by recording an exception reason.</summary>
    public List<string> Warnings { get; set; } = [];
    public bool CanClose { get; set; }
    public bool RequiresExceptionReason { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
}

public sealed class CloseBusinessDayRequest
{
    public string? ExceptionReason { get; set; }
}

public sealed class CloseBusinessDayResultDto
{
    public BusinessDayDto Day { get; set; } = new();
    public bool AlreadyClosed { get; set; }
}

public sealed class TerminalSyncStatusReportDto
{
    public int TerminalId { get; set; }
    public int UnsyncedCount { get; set; }
    public int FailedCount { get; set; }
    /// <summary>Age of the oldest unsynchronized outbox record, so device clock offset does not distort the server-side timestamp.</summary>
    public long? OldestUnsyncedAgeSeconds { get; set; }
}
