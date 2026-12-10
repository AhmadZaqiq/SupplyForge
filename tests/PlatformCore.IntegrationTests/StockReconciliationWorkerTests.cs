using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SupplyForge.Host.Integrations;
using SupplyForge.Inventory.Contracts.Reconciliation;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using Xunit;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// INV-011 periodic stock reconciliation worker (PLT-071 shape, mirroring
/// ReplenishmentWorkerTests): the worker resolves
/// <see cref="IStockReconciliationService"/> per sweep in a fresh scope
/// with system branch scope, logs results only, and survives failures.
/// A counting/throwing fake stands in for the service — the real
/// service's own behavior is covered by StockReconciliationTests.
/// </summary>
public sealed class StockReconciliationWorkerTests
{
    private sealed class Probe
    {
        public int Calls;
        public int SystemScopeCalls;
        public int FailuresRemaining;
    }

    private sealed class FakeReconciliationService(Probe probe, BranchScopeHolder holder)
        : IStockReconciliationService
    {
        public Task<StockReconciliationReport> ReconcileAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref probe.Calls);
            if (holder.Scope is { IsSystem: true })
            {
                Interlocked.Increment(ref probe.SystemScopeCalls);
            }

            if (Interlocked.Decrement(ref probe.FailuresRemaining) >= 0)
            {
                throw new InvalidOperationException("Injected reconciliation failure.");
            }

            return Task.FromResult(new StockReconciliationReport(
                DateTimeOffset.UtcNow, TotalStockKeysChecked: 3, DiscrepancyCount: 0, Discrepancies: []));
        }
    }

    private sealed class CapturingLoggerProvider(Probe probe) : ILoggerProvider
    {
        public List<string> CapturedLogs { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(this, probe, categoryName);
        public void Dispose() { }

        private sealed class Sink(CapturingLoggerProvider provider, Probe probe, string categoryName) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (probe)
                {
                    provider.CapturedLogs.Add($"{logLevel}:{categoryName}: {formatter(state, exception)}");
                }
            }
        }
    }

    private static (ServiceProvider Services, Probe Probe, CapturingLoggerProvider Logs, StockReconciliationWorker Worker)
        BuildWorker(TimeSpan pollInterval, int failures)
    {
        var probe = new Probe { FailuresRemaining = failures };
        var logs = new CapturingLoggerProvider(probe);

        var sc = new ServiceCollection();
        sc.AddLogging(builder => builder.AddProvider(logs));
        sc.AddSingleton(probe);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<IStockReconciliationService, FakeReconciliationService>();
        sc.AddSingleton(new StockReconciliationOptions { PollInterval = pollInterval });

        var services = sc.BuildServiceProvider();
        var worker = new StockReconciliationWorker(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<StockReconciliationOptions>(),
            services.GetRequiredService<ILogger<StockReconciliationWorker>>());
        return (services, probe, logs, worker);
    }

    [Fact]
    public async Task INV_011_Worker_RunsReconciliationOnInterval()
    {
        var (services, probe, _, worker) = BuildWorker(TimeSpan.FromMilliseconds(50), failures: 0);
        using var cts = new CancellationTokenSource();

        try
        {
            await worker.StartAsync(cts.Token);

            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref probe.Calls) < 2 && sw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(25);
            }

            Assert.True(probe.Calls >= 2, "Worker did not run reconciliation repeatedly on its interval.");
            // Every sweep ran under system branch scope (background-job rule).
            Assert.Equal(probe.Calls, probe.SystemScopeCalls);
        }
        finally
        {
            cts.Cancel();
            services.Dispose();
        }
    }

    [Fact]
    public async Task INV_011_Worker_ServiceFailure_IsLoggedAndWorkerContinues()
    {
        var (services, probe, logs, worker) = BuildWorker(TimeSpan.FromMilliseconds(50), failures: 2);
        using var cts = new CancellationTokenSource();

        try
        {
            await worker.StartAsync(cts.Token);

            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref probe.Calls) <= 2 && sw.ElapsedMilliseconds < 10000)
            {
                await Task.Delay(25);
            }

            // Calls beyond the injected failures prove the loop survived.
            Assert.True(probe.Calls > 2, "Worker did not continue after service failures.");
            Assert.Contains(logs.CapturedLogs, line => line.Contains("Stock reconciliation sweep failed."));
        }
        finally
        {
            cts.Cancel();
            services.Dispose();
        }
    }

    [Fact]
    public async Task INV_011_Worker_StopsOnCancellation()
    {
        var (services, _, _, worker) = BuildWorker(TimeSpan.FromMilliseconds(50), failures: 0);
        using var cts = new CancellationTokenSource();

        await worker.StartAsync(cts.Token);
        await Task.Delay(200);

        var stopTask = worker.StopAsync(cts.Token);
        var completed = await Task.WhenAny(stopTask, Task.Delay(5000));

        Assert.Same(stopTask, completed);
        cts.Cancel();
        services.Dispose();
    }
}
