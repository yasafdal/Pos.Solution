namespace POS.Api.Services;

/// <summary>
/// Keeps outlet business days current without anyone opening POS.Web: OPEN days become PENDING_CLOSE shortly after the 04:00 cutoff
/// and the new day is created. Uses the same idempotent, concurrency-safe ensure as the API, so restarts and multiple instances are safe.
/// </summary>
public sealed class BusinessDayRolloverService(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<BusinessDayRolloverService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int failures = 0;
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<POS.Api.Models.PosDbContext>();
                await new BusinessDayService(db, configuration).EnsureCurrentAsync(ct: stoppingToken);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // Never affects POS traffic; warn once per failure streak (e.g. BusinessDays.sql not applied yet).
                if (failures++ == 0) logger.LogWarning(ex, "Business day rollover failed; retrying every {Minutes} minutes.", Interval.TotalMinutes);
            }
        }
        while (await WaitAsync(stoppingToken));
    }

    private static async Task<bool> WaitAsync(CancellationToken ct)
    {
        try { await Task.Delay(Interval, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
