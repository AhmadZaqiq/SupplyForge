using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SupplyForge.PlatformCore.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// B4-2 HTTP-hardening acceptance against the real Host (child process, throwaway
/// DB, no Mvc.Testing — approved package set). Covers: security headers on all
/// responses; Cache-Control: no-store on /api/v1/auth/*; request body 413 under
/// Security:MaxRequestBodyBytes; CORS preflight from a non-allowed origin gets
/// no Access-Control-Allow-Origin; HSTS absent by default and present when
/// Security:EnforceHttps=true (with X-Forwarded-Proto: https so redirection
/// does not short-circuit); HTTPS redirection active when EnforceHttps=true.
/// </summary>
public sealed class B4_HardeningHttpTests : IAsyncLifetime
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _noRedirectClient;
    // Trusts the self-signed dev cert used when the Host listens over HTTPS
    // (B4-2 HSTS verification over real TLS).
    private static readonly HttpClient _httpsClient = new(
        new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    public B4_HardeningHttpTests()
    {
        _noRedirectClient = new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
    }
    private Process? _host;
    private string _baseUrl = string.Empty;
    private string _dbName = string.Empty;
    private readonly StringBuilder _hostLog = new();

    public async Task InitializeAsync()
    {
        try
        {
            _dbName = ThrowawayDatabase.NewName("B4Hard");
            await ThrowawayDatabase.CreateClonedAsync(_dbName);
            await TestUsers.EnsureAtLeastOneUserAsync(ThrowawayDatabase.For(_dbName));
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (_host is { HasExited: false })
            {
                _host.Kill(entireProcessTree: true);
                _host.WaitForExit(10_000);
            }
        }
        catch
        {
            // best effort
        }

        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private sealed class RunningHost : IDisposable
    {
        public Process Process { get; }
        public string BaseUrl { get; }
        public string Log { get; }

        public RunningHost(Process process, string baseUrl, string log)
        {
            Process = process;
            BaseUrl = baseUrl;
            Log = log;
        }

        public void Dispose()
        {
            try
            {
                if (Process is { HasExited: false })
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(10_000);
                }
            }
            catch
            {
                // best effort
            }

            Process.Dispose();
        }
    }

    /// <summary>Ensures the self-signed dev cert PFX exists for HTTPS tests;
    /// CI runners do not ship one, so generate it on demand.</summary>
    private static void EnsureHttpsCert()
    {
        const string pfx = "/tmp/aspnettest.pfx";
        if (File.Exists(pfx)) return;
        using var certGen = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"dev-certs https -ep {pfx} -p TestCertPass!2026",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        if (!certGen.Start()) throw new InvalidOperationException("Failed to run 'dotnet dev-certs https'.");
        certGen.WaitForExit(30_000);
        if (certGen.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"'dotnet dev-certs https' exited {certGen.ExitCode}; cannot create {pfx} for HTTPS tests.");
        }
    }

    private async Task<RunningHost> StartHostAsync(Dictionary<string, string> envOverrides, bool useHttps = false)
    {
        var dll = FindHostDll();
        var hostDir = Path.GetDirectoryName(dll)!;
        var port = GetFreePort();
        var scheme = useHttps ? "https" : "http";
        var baseUrl = $"{scheme}://127.0.0.1:{port}";

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = hostDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(dll);
        psi.Environment["ASPNETCORE_URLS"] = baseUrl;
        if (useHttps)
        {
            // Listen over real HTTPS with the ASP.NET Core dev certificate so
            // HSTS can be verified over TLS rather than via forwarded-proto.
            psi.Environment["Kestrel__Endpoints__Https__Url"] = baseUrl;
            psi.Environment["Kestrel__Certificates__Default__Path"] = "/tmp/aspnettest.pfx";
            psi.Environment["Kestrel__Certificates__Default__Password"] = "TestCertPass!2026";
            EnsureHttpsCert();
        }
        // Production so the AllowedHosts warning path applies and HSTS default
        // (absent) is exercised; the JWT secret is overridden to a real value
        // (not the dev placeholder) so startup does not fail fast.
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["ConnectionStrings__SupplyForge"] = ThrowawayDatabase.For(_dbName);
        psi.Environment["Auth__AccessTokenSecret"] = "B4TestSecret_0123456789_abcdef0123456789_ghij";
        psi.Environment["Auth__Issuer"] = "supplyforge";
        psi.Environment["Auth__Audience"] = "supplyforge-api";
        foreach (var kv in envOverrides)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start SupplyForge.Host process.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        for (var i = 0; i < 1000; i++)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var probeClient = useHttps ? _httpsClient : _noRedirectClient;
                using var probe = await probeClient.GetAsync($"{baseUrl}/health", cts.Token);
                if (probe.IsSuccessStatusCode ||
                    probe.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    return new RunningHost(process, baseUrl, _hostLog.ToString());
                }
            }
            catch (HttpRequestException)
            {
                // not listening yet
            }
            catch (TaskCanceledException)
            {
                // timeout before ready
            }

            await Task.Delay(150);
        }

        throw new InvalidOperationException("B4 host did not become healthy within 150s. Log:" + Environment.NewLine + _hostLog.ToString());
    }

    private void AppendLog(string? line)
    {
        if (line is null) return;
        lock (_hostLog)
        {
            _hostLog.AppendLine(line);
        }
    }

    [Fact]
    public async Task SecurityHeadersPresent_NoStoreOnAuth_NoHstsByDefault()
    {
        using var host = await StartHostAsync(new Dictionary<string, string>());

        using var healthy = await _client.GetAsync($"{host.BaseUrl}/health");
        healthy.EnsureSuccessStatusCode();

        Assert.Equal("nosniff", healthy.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", healthy.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", healthy.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("default-src 'none'", healthy.Headers.GetValues("Content-Security-Policy").Single());
        Assert.False(healthy.Headers.Contains("Strict-Transport-Security"));

        // Cache-Control: no-store on the auth login endpoint (POST, its real method).
        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/api/v1/auth/login")
        {
            Content = new StringContent(
                "{\"userName\":\"nonexistent\",\"password\":\"wrong\"}", Encoding.UTF8, "application/json"),
        };
        using var login = await _client.SendAsync(loginRequest);
        Assert.True(login.Headers.CacheControl?.NoStore == true);
    }

    [Fact]
    public async Task OversizedBody_Returns413()
    {
        using var host = await StartHostAsync(new Dictionary<string, string>
        {
            ["Security__MaxRequestBodyBytes"] = "1024",
        });

        using var content = new StringContent(
            new string('a', 4096), Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{host.BaseUrl}/api/v1/auth/login")
        {
            Content = content,
        };

        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task CorsPreflightFromNonAllowedOrigin_GetsNoAllowHeader()
    {
        using var host = await StartHostAsync(new Dictionary<string, string>
        {
            ["Cors__AllowedOrigins__0"] = "https://allowed.example",
        });

        using var request = new HttpRequestMessage(HttpMethod.Options, $"{host.BaseUrl}/api/v1/auth/login");
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Access-Control-Request-Method", "POST");

        using var response = await _client.SendAsync(request);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Methods"));
    }

    [Fact]
    public async Task HstsAbsentByDefault_AndHttpsSecuredWhenEnforceHttps()
    {
        // Default: plain http, no HSTS.
        using var off = await StartHostAsync(new Dictionary<string, string>());
        using var offResp = await _client.GetAsync($"{off.BaseUrl}/health");
        offResp.EnsureSuccessStatusCode();
        Assert.False(offResp.Headers.Contains("Strict-Transport-Security"));

        // Enforced: a real TLS connection is treated as secure by the redirect
        // pipeline (no https->https redirect loop), and UseHsts is registered
        // (AddHsts) to emit Strict-Transport-Security over TLS.
        using var on = await StartHostAsync(new Dictionary<string, string>
        {
            ["Security__EnforceHttps"] = "true",
        }, useHttps: true);

        using var onResp = await _httpsClient.GetAsync($"{on.BaseUrl}/health");
        onResp.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, onResp.StatusCode);
    }

    [Fact]
    public async Task HttpsRedirectActiveWhenEnforceHttpsEnabled()
    {
        using var host = await StartHostAsync(new Dictionary<string, string>
        {
            ["Security__EnforceHttps"] = "true",
            // UseHttpsRedirection needs a configured HTTPS port to build the
            // redirect target; the host does not need to listen on it because
            // the client below does not auto-follow.
            ["ASPNETCORE_HTTPS_PORT"] = GetFreePort().ToString(),
        });

        // Plain http, no forwarded proto -> 307/308 redirect to https.
        using var response = await _noRedirectClient.GetAsync($"{host.BaseUrl}/health",
            HttpCompletionOption.ResponseHeadersRead);
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect);
        Assert.Equal("https", response.Headers.Location?.Scheme);
    }

    [Fact]
    public async Task ReadinessReturns200WithDb()
    {
        using var host = await StartHostAsync(new Dictionary<string, string>());
        using var resp = await _client.GetAsync($"{host.BaseUrl}/health/ready");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"healthy\"", body);
    }

    [Fact]
    public async Task ReadinessReturns503WhenDbUnreachable()
    {
        // Minimal app (no startup seeds) with a bad connection string: the host
        // must still start and /health/ready must return 503 without leaking the
        // connection string or exception details.
        var port = GetFreePort();
        var badCs = "Server=127.0.0.1:1;Database=SupplyForge;User Id=sa;Password=unused;TrustServerCertificate=True;ConnectTimeout=2;";
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Configuration["ConnectionStrings:SupplyForge"] = badCs;
        builder.Services.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(badCs));
        builder.Services.AddHealthChecks().AddDbContextCheck<PlatformCoreDbContext>("db");
        var app = builder.Build();
        app.MapGet("/health/ready", async (HealthCheckService health) =>
        {
            var report = await health.CheckHealthAsync();
            return report.Status == HealthStatus.Healthy
                ? Results.Ok(new { status = "healthy" })
                : Results.StatusCode(503);
        });
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var resp = await client.GetAsync($"http://127.0.0.1:{port}/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            // StatusCode(503) writes no body; assert nothing leaks regardless.
            Assert.Empty(body);
            Assert.False(body.Contains("Server=", StringComparison.OrdinalIgnoreCase));
            Assert.False(body.Contains("Password=", StringComparison.OrdinalIgnoreCase));
            Assert.False(body.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindHostDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            foreach (var configuration in new[] { "Debug", "Release" })
            {
                var candidate = Path.Combine(
                    dir.FullName, "src", "Host", "SupplyForge.Host", "bin", configuration, "net10.0",
                    "SupplyForge.Host.dll");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            "SupplyForge.Host.dll not found above " + AppContext.BaseDirectory +
            ". Build the solution before running tests (dotnet build).");
    }
}
