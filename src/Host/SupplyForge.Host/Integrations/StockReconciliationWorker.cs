using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SupplyForge.Inventory.Contracts.Reconciliation;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// INV-011 / PLT-071: Background driver for the periodic stock
/// reconciliation job. Each sweep runs in its own DI scope so the scoped
/// <see cref="IStockReconciliationService"/> is fresh, and the loop never
/// dies on a single failed sweep. Branch scope is set to system-wide for
/// the sweep duration (background jobs are the only place this is done —
/// never from HTTP), mirroring <see cref="ReconciliationWorker"/>.
/// Logs results only — the reconciliation itself is read-only (INV-011).
/// </summary>
public sealed class StockReconciliationWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly StockReconciliationOptions _options;
    private readonly ILogger<StockReconciliationWorker> _logger;

    public StockReconciliationWorker(
        IServiceScopeFactory scopeFactory,
        StockReconciliationOptions options,
        ILogger<StockReconciliationWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.PollInterval, stoppingToken);

                using var scope = _scopeFactory.CreateScope();
                var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
                holder.Scope = SystemBranchScope.Create();

                var service = scope.ServiceProvider.GetRequiredService<IStockReconciliationService>();
                var report = await service.ReconcileAsync(stoppingToken);

                if (report.DiscrepancyCount > 0)
                {
                    _logger.LogWarning(
                        "Stock reconciliation sweep found {DiscrepancyCount} discrepancies across {TotalStockKeysChecked} stock keys.",
                        report.DiscrepancyCount,
                        report.TotalStockKeysChecked);
                }
                else
                {
                    _logger.LogInformation(
                        "Stock reconciliation sweep complete: {TotalStockKeysChecked} stock keys checked, no discrepancies.",
                        report.TotalStockKeysChecked);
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
                _logger.LogError(ex, "Stock reconciliation sweep failed.");
            }
        }
    }
}
