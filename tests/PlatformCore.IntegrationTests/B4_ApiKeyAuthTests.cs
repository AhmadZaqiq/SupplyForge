using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SupplyForge.Host.Api;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Application.Integrations;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// B4-4: "ApiKey" authentication scheme (header X-Api-Key) acceptance tests.
/// Runs against a throwaway database via a child-process Host (never the
/// shared dev database). Every status code, ProblemDetails body and response
/// shape must stay identical to the previous manual-check implementation.
/// </summary>
public sealed class B4_ApiKeyAuthTests : IAsyncLifetime
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private Process? _host;
    private string _baseUrl = string.Empty;
    private string _dbName = string.Empty;
    private string _secret = string.Empty;
    private string _issuer = string.Empty;
    private string _audience = string.Empty;
    private readonly StringBuilder _hostLog = new();

    // API-key fixtures inserted into the throwaway database.
    private string _validSecret = string.Empty;
    private string _revokedSecret = string.Empty;
    private string _expiredSecret = string.Empty;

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
        _dbName = ThrowawayDatabase.NewName("PlatB4ApiKey");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
        var connectionString = ThrowawayDatabase.For(_dbName);

        // Insert API keys directly into the throwaway database.
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var audit = new PlatformSharedServices(db, TimeProvider.System);
        var service = new ApiKeyService(db, audit, TimeProvider.System);

        var valid = await service.IssueAsync(
            "b4-valid-key", new[] { "platform.user.read" },
            DateTimeOffset.UtcNow.AddDays(30), null);
        _validSecret = valid.Secret;

        var revoked = await service.IssueAsync(
            "b4-revoked-key", Array.Empty<string>(), null, null);
        _revokedSecret = revoked.Secret;
        await service.RevokeAsync(revoked.Id);

        var expired = await service.IssueAsync(
            "b4-expired-key", Array.Empty<string>(),
            DateTimeOffset.UtcNow.AddDays(-1), null);
        _expiredSecret = expired.Secret;

        // Read the Host's JWT config so we can build a JWT for the
        // "JWT does not authenticate the ApiKey scheme" test.
        var hostDir = Path.GetDirectoryName(FindHostDll())!;
        ReadHostAuthConfig(hostDir);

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
        psi.Environment["ConnectionStrings__SupplyForge"] = connectionString;

        _host = new Process { StartInfo = psi };
        _host.OutputDataReceived += (_, e) => AppendHostLog(e.Data);
        _host.ErrorDataReceived += (_, e) => AppendHostLog(e.Data);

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
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException) { /* not listening yet */ }
            catch (TaskCanceledException) { /* timeout before listener ready */ }
            await Task.Delay(150);
        }

        string logTail;
        lock (_hostLog) { logTail = _hostLog.ToString(); }
        throw new InvalidOperationException(
            "SupplyForge.Host did not become healthy within 45s. Host log:" + Environment.NewLine + logTail);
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
        catch (InvalidOperationException) { /* process already gone */ }
        finally
        {
            _host?.Dispose();
            _client.Dispose();
            await ThrowawayDatabase.DropAsync(_dbName);
        }
    }

    [Fact]
    public async Task ValidKey_Returns200_WithKeyShape()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{ApiRoutes.V1}/api-keys/me");
        request.Headers.Add("X-Api-Key", _validSecret);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("id", out var id));
        Assert.True(root.TryGetProperty("publicId", out var publicId));
        Assert.True(root.TryGetProperty("name", out var name));
        Assert.True(root.TryGetProperty("scopes", out var scopes));
        Assert.Equal("b4-valid-key", name.GetString());
        Assert.Equal(
            new[] { "platform.user.read" },
            scopes.EnumerateArray().Select(s => s.GetString()!).ToArray());
    }

    [Fact]
    public async Task MissingKey_Returns401_MissingApiKey()
    {
        using var response = await _client.GetAsync($"{_baseUrl}{ApiRoutes.V1}/api-keys/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertProblemBody(response, "missing_api_key", "missing_api_key");
    }

    [Fact]
    public async Task InvalidKey_Returns401_InvalidApiKey()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{ApiRoutes.V1}/api-keys/me");
        request.Headers.Add("X-Api-Key", "definitely-not-a-valid-key");
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertProblemBody(response, "invalid_api_key", "invalid_api_key");
    }

    [Fact]
    public async Task RevokedKey_Returns401_InvalidApiKey()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{ApiRoutes.V1}/api-keys/me");
        request.Headers.Add("X-Api-Key", _revokedSecret);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertProblemBody(response, "invalid_api_key", "invalid_api_key");
    }

    [Fact]
    public async Task ExpiredKey_Returns401_InvalidApiKey()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{ApiRoutes.V1}/api-keys/me");
        request.Headers.Add("X-Api-Key", _expiredSecret);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertProblemBody(response, "invalid_api_key", "invalid_api_key");
    }

    [Fact]
    public async Task JwtDoesNotAuthenticateApiKeyScheme_Returns401_MissingApiKey()
    {
        var token = BuildJwt();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{ApiRoutes.V1}/api-keys/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // No X-Api-Key header: JWT must not satisfy the ApiKey scheme.
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertProblemBody(response, "missing_api_key", "missing_api_key");
    }

    [Fact]
    public async Task ApiKeyDoesNotAuthenticateJwtOnlyEndpoint_Returns401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{ApiRoutes.Notifications.Mine}");
        request.Headers.Add("X-Api-Key", _validSecret);
        // No Bearer token: the API key must not authenticate a JWT-only endpoint.
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task KeyValueNeverLogged()
    {
        string log;
        lock (_hostLog) { log = _hostLog.ToString(); }
        Assert.DoesNotContain(_validSecret, log);
        Assert.DoesNotContain(_revokedSecret, log);
        Assert.DoesNotContain(_expiredSecret, log);
    }

    private static async Task AssertProblemBody(HttpResponseMessage response, string title, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(title, root.GetProperty("title").GetString());
        Assert.Equal(code, root.GetProperty("code").GetString());
        Assert.Equal(StatusCodes.Status401Unauthorized, root.GetProperty("status").GetInt32());
    }

    private string BuildJwt()
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: _issuer,
            audience: _audience,
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, Guid.NewGuid().ToString()),
                new Claim(JwtRegisteredClaimNames.Email, "b4-apikey@test.local"),
            },
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private void AppendHostLog(string? line)
    {
        if (line is null) return;
        lock (_hostLog) { _hostLog.AppendLine(line); }
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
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

    private void ReadHostAuthConfig(string hostDir)
    {
        var path = Path.Combine(hostDir, "appsettings.json");
        using var doc = JsonDocument.Parse(
            File.ReadAllText(path),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var auth = doc.RootElement.GetProperty("Auth");
        _issuer = auth.GetProperty("Issuer").GetString()!;
        _audience = auth.GetProperty("Audience").GetString()!;
        _secret = auth.GetProperty("AccessTokenSecret").GetString()!;
    }
}
