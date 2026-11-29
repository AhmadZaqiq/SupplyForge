using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SupplyForge.Inventory.Infrastructure;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// PLT-071 / INV-060 / INV-061: background worker that runs replenishment
/// reorder-point checks on a configurable interval. Each sweep runs in its own
/// DI scope so the scoped ReplenishmentService is fresh; the loop never dies on
/// a single failed sweep.
/// </summary>
public sealed class ReplenishmentWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ReplenishmentOptions _options;
    private readonly ILogger<ReplenishmentWorker> _logger;

    public ReplenishmentWorker(
        IServiceScopeFactory scopeFactory,
        ReplenishmentOptions options,
        ILogger<ReplenishmentWorker> logger)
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
                var service = scope.ServiceProvider.GetRequiredService<ReplenishmentService>();
                await service.CheckReorderPointsAsync(stoppingToken);
                await service.ClearRecoveredAlertsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // Host shutdown.
            }
            catch (Exception ex)
            {
                // A sweep failure must not kill the loop — a dead loop would
                // silently stop reorder-point monitoring.
                _logger.LogError(ex, "Replenishment sweep failed.");
            }
        }
    }
}
