# A1-12 Batch 5a — Replenishment Background Service: Implementation Plan

**Plan mode.** Implementation-ready plan. No source changes made by this plan. To be executed by an implementation-capable agent.

## Goal

Add `ReplenishmentWorker : BackgroundService` that polls `ReplenishmentService.CheckReorderPointsAsync` + `ClearRecoveredAlertsAsync` on a configurable interval, satisfying INV-060 (P1A), INV-061 (P1A), and PLT-071 (P1A).

## Scope (Batch 5a ONLY)

- Add `ReplenishmentWorker` BackgroundService in `src/Host/SupplyForge.Host/Integrations/`
- Register as hosted service in `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs`
- Configure polling interval via `ReplenishmentOptions` bound from config, validated at startup
- Graceful cancellation via `CancellationToken`
- Log sweep failures without terminating the worker loop
- Add regression tests for worker execution, failure isolation, and cancellation

## Out of scope (not this batch)

- No Batch 5b (INV-011 reconciliation) or Batch 5c (INV-013 history query) changes
- No HTTP endpoints
- No automatic stock corrections
- No architecture changes, no new interfaces
- No `SemaphoreSlim` or other synchronization (BackgroundService loop is already sequential)
- No unrelated refactoring

## Files affected

**New file:**
- `src/Host/SupplyForge.Host/Integrations/ReplenishmentWorker.cs` — BackgroundService implementation

**Modified file:**
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — register `ReplenishmentOptions` + `ReplenishmentWorker` hosted service

**New test file:**
- `tests/PlatformCore.IntegrationTests/ReplenishmentWorkerTests.cs` — worker sweep execution, failure isolation, cancellation

## Design decisions (grounded in existing code)

### DI registration (follows existing project conventions)

`OutboxOptions` at `ServiceCollectionExtensions.cs:100-105` is the model:
```csharp
var outboxOptions = configuration.GetSection(OutboxOptions.SectionName).Get<OutboxOptions>()
    ?? new OutboxOptions();
outboxOptions.Validate();
services.AddSingleton(outboxOptions);
services.AddScoped<OutboxDispatcher>();
services.AddHostedService<OutboxDispatcherWorker>();
```
The worker constructor takes `OutboxOptions options` directly (not `IOptions<OutboxOptions>`). `AddHostedService<T>()` registers T as a singleton internally — no separate `AddSingleton<T>()` needed.

Apply the same pattern to `ReplenishmentOptions`:
- Bind from `Replenishment` config section, fallback to `new ReplenishmentOptions()`
- Call `Validate()` at startup (fail closed)
- `services.AddSingleton(replenishmentOptions)` (the instance)
- `services.AddHostedService<ReplenishmentWorker>()` (registers worker as singleton internally)

### Concurrency

Remove `SemaphoreSlim`. `BackgroundService.ExecuteAsync` runs sweeps sequentially in a single `while` loop — the next sweep starts only after the previous one completes (or fails and is caught). No additional synchronization is needed.

### Startup scheduling

Wait for the first `PollInterval` before executing the first sweep (consistent with `OutboxDispatcherWorker.cs:35` and `NotificationRetryWorker.cs:40`). Rationale: matches existing worker conventions, avoids a startup burst of background work before the host is fully serving traffic, and lets configuration and DI be fully established before the first sweep.

### Service method ordering

Call `CheckReorderPointsAsync` then `ClearRecoveredAlertsAsync` sequentially, each in its own ambient session (each method creates its own `IDbSession` and commits independently). Do **not** claim a cross-sweep correctness guarantee for the ordering — each service method manages its own transaction and query filter independently (`IsAlerted = 0` vs `IsAlerted = 1`, disjoint sets). The ordering is simply the natural sequence: detect new breaches first, then clear recovered ones.

### Error handling

Follow `OutboxDispatcherWorker.cs:45-48` and `NotificationRetryWorker.cs:52-57`: wrap sweep body in try/catch, log `LogError`, continue the loop. Never let one failed sweep terminate the worker.

### System branch scope

`ReplenishmentService` uses `IDbSessionFactory.BeginAsync()` internally. Background jobs use the default `BranchScopeHolder` (`SystemBranchScope.Create()` — fail-closed `NoBranchScope`), appropriate per `ServiceCollectionExtensions.cs:227`.

## Exact code changes

### 1. New file: `src/Host/SupplyForge.Host/Integrations/ReplenishmentWorker.cs`

Follow the `OutboxDispatcherWorker` / `NotificationRetryWorker` pattern exactly:

```csharp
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
```

And `ReplenishmentOptions` (can be in the same file or a separate file — follow `OutboxOptions` pattern which is its own file; here it's small enough to co-locate, but `OutboxOptions` is its own file, so I'll keep it separate):

**New file:** `src/Host/SupplyForge.Host/Integrations/ReplenishmentOptions.cs`

```csharp
namespace SupplyForge.Host.Integrations;

/// <summary>
/// PLT-071 / INV-060 / INV-061: replenishment worker knobs. Bound and
/// validated at startup so an invalid value fails closed before traffic is
/// served (same pattern as OutboxOptions).
/// </summary>
public sealed class ReplenishmentOptions
{
    public const string SectionName = "Replenishment";

    /// <summary>Interval between replenishment sweeps.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(5);

    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "Replenishment:PollInterval must be greater than zero.");
        }
    }
}
```

### 2. Modified: `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs`

After line 218 (`services.AddScoped<...ReplenishmentService>()`), add:

```csharp
// A1-8: replenishment worker (INV-060, INV-061, PLT-071).
var replenishmentOptions = configuration.GetSection(ReplenishmentOptions.SectionName)
    .Get<ReplenishmentOptions>() ?? new ReplenishmentOptions();
replenishmentOptions.Validate();
services.AddSingleton(replenishmentOptions);
services.AddHostedService<SupplyForge.Host.Integrations.ReplenishmentWorker>();
```

### 3. New test file: `tests/PlatformCore.IntegrationTests/ReplenishmentWorkerTests.cs`

Tests against real SQL Server (throwaway database pattern from `ReplenishmentTests.cs`):

- **Worker executes a sweep** — seed reorder-point data, start worker with short poll interval, wait for one sweep, verify `IsAlerted` set and outbox `StockBelowReorderPoint` row published, then cancel.
- **Worker failure does not terminate loop** — inject a failure (e.g., DB trigger that makes a sweep fail, or a service that throws), verify the loop continues and a subsequent sweep succeeds.
- **Cancellation stops the loop** — start worker, cancel token, verify `ExecuteAsync` completes (loop exits) without hanging.

Use `ThrowawayDatabase.CreateAsync` / `DropAsync` pattern with real EF Core migrations. Inject service dependencies via `ServiceCollection` matching `ReplenishmentTests.cs` setup. Avoid mocking `ReplenishmentService` — test the real worker against the real service.

## Verification steps

1. `dotnet build SupplyForge.slnx` — 0 errors, 0 warnings
2. `dotnet format SupplyForge.slnx --verify-no-changes` — exit 0
3. `dotnet test tests/Inventory.IntegrationTests/... --filter "FullyQualifiedName~ReplenishmentTests"` — existing tests pass (regression)
4. `dotnet test tests/PlatformCore.IntegrationTests/... --filter "FullyQualifiedName~ReplenishmentWorkerTests"` — new worker tests pass
5. `dotnet test tests/ArchitectureTests/...csproj` — 21/21 pass

Run test projects sequentially, never in parallel.

## Risks

| Risk | Mitigation |
|------|------------|
| Poll interval too frequent | Default 5 minutes, configurable via `Replenishment:PollInterval` |
| One failed sweep kills worker | try/catch + log + continue loop pattern (same as existing workers) |
| DbContext disposed before async completes | `using var scope` disposed after awaits complete |
| Missing system branch scope | Default `BranchScopeHolder` is `SystemBranchScope.Create()` (fail-closed) |

## Files read (context)

- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/ReplenishmentService.cs` (115 lines)
- `src/Modules/Inventory/SupplyForge.Inventory.Infrastructure/AvailabilityCalculator.cs` (110 lines)
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` (DI registration, lines 94-105, 218)
- `src/Host/SupplyForge.Host/Integrations/OutboxDispatcherWorker.cs` (51 lines — BackgroundService pattern)
- `src/Host/SupplyForge.Host/Notifications/NotificationRetryWorker.cs` (93 lines — BackgroundService pattern)
- `tests/Inventory.IntegrationTests/ReplenishmentTests.cs` (504 lines — existing tests to preserve)
- `docs/prd/05-03-inventory-INV.md` (INV-011, INV-013, INV-060, INV-061)
- `docs/prd/05-01-platform-core-PLT.md` (PLT-071)

## Decision point

This plan is implementation-ready. Execute Batch 5a only — do not proceed to 5b or 5c without separate approval.
