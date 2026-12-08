using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Host.Integrations;

/// <summary>
/// IDEM-06: background driver that periodically reclaims expired, completed
/// idempotency keys. The Host owns the loop (composition root, MOD-1); the delete
/// logic lives in the Platform Core store (<see cref="IIdempotencyCleanup"/>).
/// Each sweep runs in its own DI scope so the scoped store / <c>PlatformCoreDbContext</c>
/// are fresh, and the loop never dies on a single failed sweep (a dead loop would
/// silently stop reclamation and let the table grow unbounded).
/// </summary>
public sealed class IdempotencyCleanupWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IdempotencyCleanupOptions _options;
    private readonly ILogger<IdempotencyCleanupWorker> _logger;

    public IdempotencyCleanupWorker(
        IServiceScopeFactory scopeFactory,
        IdempotencyCleanupOptions options,
        ILogger<IdempotencyCleanupWorker> logger)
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
                var cleaner = scope.ServiceProvider.GetRequiredService<IIdempotencyCleanup>();
                var deleted = await cleaner.CleanupExpiredAsync(_options.BatchSize, stoppingToken);
                if (deleted > 0)
                {
                    _logger.LogInformation("Reclaimed {Count} expired idempotency keys.", deleted);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // Host shutdown.
            }
            catch (Exception ex)
            {
                // A sweep failure must not kill the loop — a dead loop would
                // silently stop reclamation.
                _logger.LogError(ex, "Idempotency cleanup sweep failed.");
            }
        }
    }
}