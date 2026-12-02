using System;
using System.Collections.Generic;
using System.Linq;
using POS.Client.Data;

namespace POS.Client.Services
{
    /// <summary>Terminal outbox status reported to the Close Day dashboard.</summary>
    public static class OutboxSyncSummary
    {
        // The API rejects older ages; a stuck ancient row must still report (as "at least a year").
        public const long MaxReportableAgeSeconds = 366L * 24 * 3600;

        // Outbox rows of these types are stamped in Asia/Manila wall-clock time; the rest in UTC.
        private static readonly HashSet<string> ManilaStampedTypes = new(StringComparer.Ordinal)
        {
            "Order", "SHIFT_OPEN", "SHIFT_CLOSE", "CASH_MOVEMENT", "ADVANCE_ORDER", "ADVANCE_STATUS", "ADVANCE_PAYMENT"
        };

        /// <summary>Unsynced/failed counts and the age of the oldest unsynced record (failed = not in the automatic retry pipeline).</summary>
        public static (int Unsynced, int Failed, long? OldestAgeSeconds) Summarize(IEnumerable<LocalSyncOutbox> outbox, DateTime nowUtc)
        {
            var pending = outbox.Where(o => o.Status != "SYNCED").ToList();
            if (pending.Count == 0) return (0, 0, null);
            int failed = pending.Count(o => o.Status is not ("PENDING" or "RETRY_PENDING" or "UPLOADING"));
            DateTime oldestUtc = pending.Min(o => ManilaStampedTypes.Contains(o.EntityType)
                ? POS.Shared.Services.BusinessDayClock.ManilaToUtc(DateTime.SpecifyKind(o.CreatedAt, DateTimeKind.Unspecified))
                : DateTime.SpecifyKind(o.CreatedAt, DateTimeKind.Utc));
            return (pending.Count, failed, Math.Clamp((long)(nowUtc - oldestUtc).TotalSeconds, 0L, MaxReportableAgeSeconds));
        }
    }
}
