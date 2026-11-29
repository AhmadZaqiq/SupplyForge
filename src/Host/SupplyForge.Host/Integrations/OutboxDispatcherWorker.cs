using SupplyForge.Integrations.Infrastructure.Outbox;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// OUT-02 / OUT-03 / MOD-TXN-03: background driver for the outbox dispatcher.
/// The Host owns the loop (composition root, MOD-1); the dispatch logic lives
/// in Integrations infrastructure (OUT-01). Each sweep runs in its own DI scope
/// so the scoped <see cref="OutboxDispatcher"/> and its <c>IntegrationsDbContext</c>
/// are fresh, and the loop never dies on a single failed sweep (a dead loop
/// would silently strand Pending rows).
/// </summary>
public sealed class OutboxDispatcherWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxDispatcherWorker> _logger;

    public OutboxDispatcherWorker(
        IServiceScopeFactory scopeFactory,
        OutboxOptions options,
        ILogger<OutboxDispatcherWorker> logger)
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
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                await dispatcher.DispatchOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // Host shutdown.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox dispatch sweep failed.");
            }
        }
    }
}