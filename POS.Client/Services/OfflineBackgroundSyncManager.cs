using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using POS.Client.Data;
using POS.Client.Services;

namespace POS.Client.Workers
{
    public interface IOfflineBackgroundSyncService
    {
        // resetFailedItems: only explicit user "sync" buttons re-queue NEEDS_ATTENTION rows, so the retry cap holds for automatic triggers.
        Task<bool> TriggerManualSyncAsync(CancellationToken cancellationToken = default, bool resetFailedItems = false);
    }

    public class OfflineBackgroundSyncManager : BackgroundService, IOfflineBackgroundSyncService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly IToastService _toastService;
        private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(30);
        private readonly SemaphoreSlim _syncLock = new(1, 1);
        private TerminalConnectivityState _lastConnectivityState = TerminalConnectivityState.Unknown;
        private int _lastReportedFailedOutboxCount = 0;

        public OfflineBackgroundSyncManager(IServiceProvider serviceProvider, IToastService toastService)
        {
            _serviceProvider = serviceProvider;
            _toastService = toastService;
        }

        private void SafeNotify(Action action)
        {
            try { action(); } catch { }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Initial startup delay allowing local DB initialization
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

            // Startup recovery happens inside the first cycle under _syncLock: stale UPLOADING rows are recovered every cycle,
            // and the first online cycle counts as "reconnected" (state starts Unknown), which re-queues NEEDS_ATTENTION once.
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunSyncCycleAsync(stoppingToken, includeReferenceSync: false, resetFailedItems: false, lockTimeout: TimeSpan.Zero);
                await Task.Delay(_pollInterval, stoppingToken);
            }
        }

        public async Task<bool> TriggerManualSyncAsync(CancellationToken cancellationToken = default, bool resetFailedItems = false)
        {
            return await RunSyncCycleAsync(cancellationToken, includeReferenceSync: true, resetFailedItems: resetFailedItems, lockTimeout: TimeSpan.FromSeconds(10));
        }

        private async Task<bool> RunSyncCycleAsync(CancellationToken cancellationToken, bool includeReferenceSync, bool resetFailedItems, TimeSpan lockTimeout)
        {
            if (!await _syncLock.WaitAsync(lockTimeout, cancellationToken))
            {
                return false; // Sync cycle already running or timed out
            }

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var connectivityService = scope.ServiceProvider.GetRequiredService<IPosConnectivityService>();
                var state = await connectivityService.CheckConnectivityAsync(cancellationToken);
                bool reconnected = _lastConnectivityState != TerminalConnectivityState.OnlineAndHealthy
                    && state == TerminalConnectivityState.OnlineAndHealthy;
                _lastConnectivityState = state;

                if (state != TerminalConnectivityState.OnlineAndHealthy)
                {
                    return false; // Backend not ready
                }

                var syncService = scope.ServiceProvider.GetRequiredService<IOfflineTransactionSyncService>();
                var coordinator = scope.ServiceProvider.GetRequiredService<IOfflineSyncCoordinator>();
                var httpClient = scope.ServiceProvider.GetRequiredService<HttpClient>();
                var session = scope.ServiceProvider.GetRequiredService<PosSessionService>();

                await coordinator.RecoverStaleUploadingRecordsAsync(TimeSpan.FromMinutes(2));
                if (resetFailedItems || reconnected)
                {
                    await syncService.ResetFailedOutboxItemsForRetryAsync();
                }

                if (!await DeviceActivationService.EnsureOnlineBearerTokenAsync(httpClient, session, forceRefresh: resetFailedItems))
                {
                    if (!await DeviceActivationService.EnsureOnlineBearerTokenAsync(httpClient, session, forceRefresh: false))
                    {
                        // Cashier token refused (e.g. cashier restricted after closing): a terminal-only token still uploads queued work.
                        // This scope's HttpClient is private to the cycle, so the UI's auth header is unaffected.
                        string? terminalToken = await DeviceActivationService.RequestTerminalSyncTokenAsync(httpClient, session.Terminal?.TerminalId);
                        if (terminalToken == null)
                            return false;
                        httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", terminalToken);
                    }
                }

                bool allOutboxSucceeded = true;
                int uploadedCount = 0;
                int failedCount = 0;
                var pendingItems = await syncService.GetPendingOutboxItemsAsync();
                foreach (var item in pendingItems)
                {
                    if (cancellationToken.IsCancellationRequested) break;

                    try
                    {
                        if (await coordinator.AcquireLeaseAsync(item.OutboxId, "OfflineBackgroundSyncManager", TimeSpan.FromMinutes(2)))
                        {
                            bool uploaded = await syncService.UploadTransactionAsync(item, httpClient);
                            if (uploaded)
                            {
                                uploadedCount++;
                            }
                            else
                            {
                                failedCount++;
                                allOutboxSucceeded = false;
                            }
                        }
                    }
                    catch
                    {
                        failedCount++;
                        allOutboxSucceeded = false;
                    }
                }

                if (uploadedCount > 0 && failedCount == 0)
                {
                    _lastReportedFailedOutboxCount = 0;
                    SafeNotify(() => _toastService.Success(
                        $"Synchronized {uploadedCount} pending {(uploadedCount == 1 ? "record" : "records")} with server.",
                        "Sync complete",
                        dedupeKey: "bg-sync-result"));
                }
                else if (failedCount > 0 && (resetFailedItems || failedCount != _lastReportedFailedOutboxCount))
                {
                    _lastReportedFailedOutboxCount = failedCount;
                    string syncMsg = uploadedCount > 0
                        ? $"Synchronized {uploadedCount} record(s); {failedCount} item(s) could not sync and will retry."
                        : $"{failedCount} pending {(failedCount == 1 ? "item" : "items")} could not sync and will retry automatically.";
                    SafeNotify(() => _toastService.Warning(syncMsg, "Sync incomplete", dedupeKey: "bg-sync-result"));
                }
                else if (pendingItems.Count == 0)
                {
                    _lastReportedFailedOutboxCount = 0;
                }

                int terminalId = session.Terminal?.TerminalId ?? 0;
                if (terminalId <= 0)
                {
                    using var localDb = new POS.Client.Data.LocalPosDbContext();
                    localDb.InitializeDatabase();
                    var cfg = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(localDb.TerminalConfigs.AsNoTracking());
                    terminalId = cfg?.TerminalId ?? 0;
                }

                if (terminalId > 0)
                    await ReportSyncStatusAsync(httpClient, terminalId, cancellationToken);

                bool refSyncSuccess = true;
                if (terminalId > 0)
                {
                    var refSync = scope.ServiceProvider.GetService<IReferenceDataSyncService>();
                    if (refSync != null)
                    {
                        if (includeReferenceSync)
                        {
                            refSyncSuccess = await refSync.SyncReferenceDataAsync(terminalId, httpClient);
                        }
                        else
                        {
                            try { await refSync.SyncDiscountTypesIncrementalAsync(httpClient); } catch { }
                        }
                    }
                }

                if ((reconnected || includeReferenceSync) && terminalId > 0)
                {
                    var licService = scope.ServiceProvider.GetService<IClientLicenseService>();
                    if (licService != null)
                    {
                        try
                        {
                            await licService.ValidateOnlineAsync(httpClient, terminalId, force: true);
                        }
                        catch
                        {
                            // Non-fatal: license retry cooldown handles temporary server issues
                        }
                    }
                }

                return allOutboxSucceeded && refSyncSuccess;
            }
            catch
            {
                return false;
            }
            finally
            {
                _syncLock.Release();
            }
        }

        private (int Unsynced, int Failed) _lastReportedStatus = (-1, -1);
        private DateTime _lastStatusReportUtc = DateTime.MinValue;
        private static readonly TimeSpan StatusHeartbeat = TimeSpan.FromMinutes(5);

        // Outbox writers stamp CreatedAt differently: these entity types use Asia/Manila wall-clock time, all others UTC.
        // Monitoring for the Close Day dashboard: posts only when counts change or every 5 minutes, never blocks or fails the sync cycle.
        private async Task ReportSyncStatusAsync(HttpClient httpClient, int terminalId, CancellationToken cancellationToken)
        {
            try
            {
                List<LocalSyncOutbox> pending;
                using (var localDb = new POS.Client.Data.LocalPosDbContext())
                {
                    localDb.InitializeDatabase();
                    pending = await localDb.SyncOutboxes.AsNoTracking().Where(o => o.Status != "SYNCED")
                        .Select(o => new LocalSyncOutbox { EntityType = o.EntityType, Status = o.Status, CreatedAt = o.CreatedAt }) // skip PayloadJson
                        .ToListAsync(cancellationToken);
                }
                var nowUtc = POS.Shared.Services.BusinessDayClock.UtcNow();
                var (unsynced, failed, ageSeconds) = OutboxSyncSummary.Summarize(pending, nowUtc);
                if ((unsynced, failed) == _lastReportedStatus && nowUtc - _lastStatusReportUtc < StatusHeartbeat) return;

                using var response = await httpClient.PostAsJsonAsync("api/offline-sync/terminal-status", new POS.Shared.Models.TerminalSyncStatusReportDto
                {
                    TerminalId = terminalId, UnsyncedCount = unsynced, FailedCount = failed, OldestUnsyncedAgeSeconds = ageSeconds
                }, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    _lastReportedStatus = (unsynced, failed);
                    _lastStatusReportUtc = nowUtc;
                }
            }
            catch
            {
                // Monitoring only.
            }
        }
    }
}
