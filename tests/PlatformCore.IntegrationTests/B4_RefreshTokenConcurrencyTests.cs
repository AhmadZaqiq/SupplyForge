using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Host.Api;
using SupplyForge.PlatformCore.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// B4-5: refresh-token concurrency (Defect 5). AuthService.RefreshAsync
/// serializes concurrent refreshes of the SAME token on a transaction-owned
/// <c>sp_getapplock</c> keyed by the token hash — no new column, no migration.
/// </summary>
public sealed class B4_RefreshTokenConcurrencyTests : IAsyncLifetime
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private Process? _host;
    private string _baseUrl = string.Empty;
    private string _dbName = string.Empty;
    private string _connectionString = string.Empty;
    private string _userName = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PlatB4Refresh");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
        _connectionString = ThrowawayDatabase.For(_dbName);

        // Close the bootstrap window and create a login-capable user.
        _userName = $"b4ref_{Guid.NewGuid().ToString("N")[..8]}";
        await TestUsers.CreateAsync(_connectionString, _userName, "Passw0rd!x", "B4-5");

        var port = GetFreePort();
        _baseUrl = $"http://127.0.0.1:{port}";

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = Path.GetDirectoryName(FindHostDll())!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(FindHostDll());
        psi.Environment["ASPNETCORE_URLS"] = _baseUrl;
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["ConnectionStrings__SupplyForge"] = _connectionString;

        _host = new Process { StartInfo = psi };
        _host.OutputDataReceived += (_, e) => { };
        _host.ErrorDataReceived += (_, e) => { };

        if (!_host.Start())
        {
            throw new InvalidOperationException("Failed to start SupplyForge.Host process.");
        }
        _host.BeginOutputReadLine();
        _host.BeginErrorReadLine();

        for (var i = 0; i < 300; i++)
        {
            try
            {
                var response = await _client.GetAsync($"{_baseUrl}/health");
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            await Task.Delay(150);
        }

        throw new InvalidOperationException("SupplyForge.Host did not become healthy within 45s.");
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
        catch (InvalidOperationException) { }
        finally
        {
            _host?.Dispose();
            _client.Dispose();
            await ThrowawayDatabase.DropAsync(_dbName);
        }
    }

    [Fact]
    public async Task SameRefreshToken_ConcurrentRefreshes_ExactlyOneSucceeds()
    {
        // Log in to obtain one refresh token + the user id.
        using var loginResp = await _client.PostAsync(
            $"{_baseUrl}{ApiRoutes.Auth.Login}",
            Json(new { userName = _userName, password = "Passw0rd!x" }));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
        var loginRoot = loginDoc.RootElement;
        var userId = loginRoot.GetProperty("userId").GetGuid();
        var refreshToken = loginRoot.GetProperty("refreshToken").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(refreshToken));

        // Exactly one refresh token row exists before the concurrency test.
        int beforeCount;
        await using (var beforeDb = new PlatformCoreDbContext(
            new DbContextOptionsBuilder<PlatformCoreDbContext>()
                .UseSqlServer(_connectionString, sql =>
                    sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema))
                .Options))
        {
            beforeCount = await beforeDb.RefreshTokens.CountAsync(t => t.UserId == userId);
        }
        Assert.Equal(1, beforeCount);

        // Fire 8 parallel refreshes with the SAME refresh token.
        var tasks = Enumerable.Range(0, 8).Select(_ => PostRefreshAsync(refreshToken));
        var results = await Task.WhenAll(tasks);

        var successes = results.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var failures = results.Where(r => r.StatusCode == HttpStatusCode.Unauthorized).ToList();
        Assert.Single(successes);
        Assert.Equal(7, failures.Count);

        // Every failure must be the reuse-detection response (refresh_reuse).
        foreach (var fail in failures)
        {
            using var failDoc = JsonDocument.Parse(fail.Body);
            var failRoot = failDoc.RootElement;
            Assert.Equal("refresh_reuse", failRoot.GetProperty("title").GetString());
            Assert.Equal("refresh_reuse", failRoot.GetProperty("code").GetString());
        }

        // Exactly one new token row exists: one original (now revoked) + one
        // rotated replacement.
        int afterCount;
        int activeCount;
        await using (var afterDb = new PlatformCoreDbContext(
            new DbContextOptionsBuilder<PlatformCoreDbContext>()
                .UseSqlServer(_connectionString, sql =>
                    sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema))
                .Options))
        {
            var tokens = await afterDb.RefreshTokens.Where(t => t.UserId == userId).ToListAsync();
            afterCount = tokens.Count;
            activeCount = tokens.Count(t => t.RevokedAt is null);
        }
        Assert.Equal(2, afterCount);
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> PostRefreshAsync(string refreshToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{_baseUrl}{ApiRoutes.Auth.Refresh}")
        {
            Content = Json(new { refreshToken }),
        };
        using var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static StringContent Json(object body) =>
        new(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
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
                if (File.Exists(candidate)) return candidate;
            }
            dir = dir.Parent;
        }
        throw new FileNotFoundException("SupplyForge.Host.dll not found above " + AppContext.BaseDirectory);
    }
}
