using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// FIN-039 (P1B): Background driver for the invoice reconciliation job. Each
/// sweep runs in its own DI scope so the scoped <see cref="ReconciliationJobService"/>
/// and <c>FinanceDbContext</c> are fresh, and the loop never dies on a single
/// failed sweep. Branch scope is set to system-wide for the sweep duration
/// (background jobs are the only place this is done — never from HTTP).
/// </summary>
public sealed class ReconciliationWorker : BackgroundService
{
    private const int DefaultPollIntervalMinutes = 60;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ReconciliationWorker> _logger;
    private readonly TimeSpan _pollInterval;

    public ReconciliationWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<ReconciliationWorker> logger,
        TimeSpan? pollInterval = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _pollInterval = pollInterval ?? TimeSpan.FromMinutes(DefaultPollIntervalMinutes);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_pollInterval, stoppingToken);

                using var scope = _scopeFactory.CreateScope();
                var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
                holder.Scope = SystemBranchScope.Create();

                var job = scope.ServiceProvider.GetRequiredService<ReconciliationJobService>();
                var mismatchCount = await job.RunAsync(stoppingToken);

                if (mismatchCount > 0)
                {
                    _logger.LogWarning(
                        "Reconciliation sweep found {MismatchCount} mismatches.",
                        mismatchCount);
                }
                else
                {
                    _logger.LogInformation(
                        "Reconciliation sweep complete: no mismatches.");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // Host shutdown.
            }
            catch (Exception ex)
            {
                // A sweep failure must not kill the loop — a dead loop would
                // silently stop reconciliation monitoring.
                _logger.LogError(ex, "Reconciliation sweep failed.");
            }
        }
    }
}
