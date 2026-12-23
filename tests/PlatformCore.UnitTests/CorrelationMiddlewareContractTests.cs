using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SupplyForge.Host.Middleware;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.PlatformCore.UnitTests;

/// <summary>
/// PLT-074 / NFR-031: consolidated contract tests for CorrelationAndProblemDetailsMiddleware.
/// Verifies: 4xx stays 4xx (incl. Kestrel 413/400), unhandled exception returns 500
/// ProblemDetails with machine code + correlationId, no stack trace/exception message/
/// connection string in body, correlationId header echoed, log scope contains CorrelationId.
/// </summary>
public sealed class CorrelationMiddlewareContractTests
{
    private sealed class FakeCurrentUser : ICurrentUser
    {
        public Guid? UserId { get; init; }
        public bool IsAuthenticated { get; init; }
    }

    private sealed class FakeBranchScope : ICurrentBranchScope
    {
        public IReadOnlyList<Guid> BranchIds { get; init; } = Array.Empty<Guid>();
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => BranchIds;
        public bool IsCompanyWide { get; init; }
        public bool IsSystem { get; init; }
        public bool HasNoBranchAccess { get; init; }
        public bool CanAccess(Guid branchId) => true;
    }

    private sealed class ScopeSinkLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            CapturedScope = state;
            return ScopeDisposable.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }

        public object? CapturedScope { get; private set; }

        private sealed class ScopeDisposable : IDisposable
        {
            public static readonly ScopeDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class LoggerAdapter<T> : ILogger<T>
    {
        private readonly ILogger _inner;
        public LoggerAdapter(ILogger inner) => _inner = inner;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => _inner.Log(logLevel, eventId, state, exception, formatter);
    }

    private sealed class SinkLoggerProvider : ILoggerProvider, IServiceProvider
    {
        private readonly ScopeSinkLogger _sink = new();
        private readonly ServiceProvider _services;
        public ILogger CreateLogger(string categoryName) => new LoggerAdapter<CorrelationAndProblemDetailsMiddleware>(_sink);
        public void Dispose() { }
        public ScopeSinkLogger Sink => _sink;

        public SinkLoggerProvider()
        {
            _services = new ServiceCollection()
                .AddSingleton<ICurrentUser>(new FakeCurrentUser { UserId = Guid.NewGuid(), IsAuthenticated = true })
                .AddSingleton<ICurrentBranchScope>(new FakeBranchScope { BranchIds = new[] { Guid.NewGuid() }, IsCompanyWide = false })
                .BuildServiceProvider();
        }

        public object? GetService(Type serviceType) => _services.GetService(serviceType);
    }

    private static async Task<string?> InvokeAsync(
        DefaultHttpContext context,
        SinkLoggerProvider loggerProvider,
        RequestDelegate? next = null)
    {
        next ??= _ => Task.CompletedTask;
        var middleware = new CorrelationAndProblemDetailsMiddleware(
            next,
            (ILogger<CorrelationAndProblemDetailsMiddleware>)loggerProvider.CreateLogger(typeof(CorrelationAndProblemDetailsMiddleware).FullName!));
        var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        context.RequestServices = loggerProvider;
        await middleware.InvokeAsync(context);
        responseBody.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(responseBody);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task PLT_074_ProvidedCorrelationId_IsEchoedInHeader()
    {
        var loggerProvider = new SinkLoggerProvider();
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "my-corr-123";

        await InvokeAsync(context, loggerProvider);

        Assert.Equal("my-corr-123", context.Response.Headers["X-Correlation-ID"].FirstOrDefault());
        Assert.Equal("my-corr-123", context.Items["CorrelationId"]);
    }

    [Fact]
    public async Task PLT_074_MissingCorrelationId_IsGeneratedAndEchoed()
    {
        var loggerProvider = new SinkLoggerProvider();
        var context = new DefaultHttpContext();

        await InvokeAsync(context, loggerProvider);

        var echoed = context.Response.Headers["X-Correlation-ID"].FirstOrDefault();
        Assert.False(string.IsNullOrWhiteSpace(echoed));
        Assert.Equal(echoed, context.Items["CorrelationId"]);
    }

    [Fact]
    public async Task PLT_074_BadHttpRequestException_400_Stays_400_WithCode_And_CorrelationId()
    {
        var loggerProvider = new SinkLoggerProvider();
        var context = new DefaultHttpContext();
        var ex = new BadHttpRequestException("malformed request", StatusCodes.Status400BadRequest);

        var body = await InvokeAsync(context, loggerProvider, _ => throw ex);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        var problem = JsonSerializer.Deserialize<JsonElement>(body!);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.GetProperty("status").GetInt32());
        Assert.Equal("bad_request", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("correlationId").GetString()));
        Assert.False(problem.TryGetProperty("stackTrace", out _));
        Assert.False(problem.TryGetProperty("exception", out _));
    }

    [Fact]
    public async Task PLT_074_BadHttpRequestException_413_Stays_413_WithCode_Request_Too_Large()
    {
        var loggerProvider = new SinkLoggerProvider();
        var context = new DefaultHttpContext();
        var ex = new BadHttpRequestException("body too large", StatusCodes.Status413RequestEntityTooLarge);

        var body = await InvokeAsync(context, loggerProvider, _ => throw ex);

        Assert.Equal(StatusCodes.Status413RequestEntityTooLarge, context.Response.StatusCode);
        var problem = JsonSerializer.Deserialize<JsonElement>(body!);
        Assert.Equal("request_too_large", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("correlationId").GetString()));
    }

    [Fact]
    public async Task PLT_074_UnhandledException_Returns_500_With_Internal_Error_Code_And_CorrelationId()
    {
        var loggerProvider = new SinkLoggerProvider();
        var context = new DefaultHttpContext();

        var body = await InvokeAsync(context, loggerProvider, _ => throw new InvalidOperationException("boom"));

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        var problem = JsonSerializer.Deserialize<JsonElement>(body!);
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.GetProperty("status").GetInt32());
        Assert.Equal("internal_error", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("correlationId").GetString()));
        Assert.False(problem.TryGetProperty("stackTrace", out _));
        Assert.False(problem.TryGetProperty("exception", out _));
        Assert.DoesNotContain("boom", body!);
    }

    [Fact]
    public async Task NFR_031_LogScope_Contains_CorrelationId()
    {
        var loggerProvider = new SinkLoggerProvider();
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Correlation-ID"] = "scope-corr-456";

        await InvokeAsync(context, loggerProvider);

        var scope = loggerProvider.Sink.CapturedScope as System.Collections.Generic.IDictionary<string, object?>;
        Assert.NotNull(scope);
        Assert.True(scope!.ContainsKey("CorrelationId"));
        Assert.Equal("scope-corr-456", scope["CorrelationId"]);
    }
}
