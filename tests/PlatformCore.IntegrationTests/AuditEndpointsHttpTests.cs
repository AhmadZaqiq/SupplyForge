using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// AUDIT-READ-1 inc. 3: HTTP acceptance for GET /api/v1/audit against the
/// real Host process (same child-process harness as HttpAuthMatrixTests —
/// no Mvc.Testing in the approved package set). Covers the SEC-13 401/403
/// discrimination, branch-scoped rows (PLT-045), BRN-012 foreign-branch
/// 404, PLT-076 paging, and the 400 validation shape.
/// </summary>
public sealed class AuditEndpointsHttpTests : IAsyncLifetime
{
    private string _dbName = ThrowawayDatabase.NewName("PlatAuditHttp");

    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private Process? _host;
    private string _baseUrl = string.Empty;
    private readonly StringBuilder _hostLog = new();

    private const string Password = "Passw0rd!x";

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws:
            // drop the half-created throwaway database here instead.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
        await TestUsers.EnsureAtLeastOneUserAsync(ThrowawayDatabase.For(_dbName));

        var dll = FindHostDll();
        var hostDir = Path.GetDirectoryName(dll)!;
        var port = GetFreePort();
        _baseUrl = $"http://127.0.0.1:{port}";

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = hostDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(dll);
        psi.Environment["ASPNETCORE_URLS"] = _baseUrl;
        // Development: the Host rejects the repository placeholder auth
        // secret outside Development (same as HttpAuthMatrixTests).
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["ConnectionStrings__SupplyForge"] = ThrowawayDatabase.For(_dbName);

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
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (TaskCanceledException)
            {
                // Timeout before listener is ready.
            }

            await Task.Delay(150);
        }

        string logTail;
        lock (_hostLog)
        {
            logTail = _hostLog.ToString();
        }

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
        catch (InvalidOperationException)
        {
            // Process already gone.
        }
        finally
        {
            _host?.Dispose();
            _client.Dispose();
            await ThrowawayDatabase.DropAsync(_dbName);
        }
    }

    private void AppendHostLog(string? line)
    {
        if (line is null) return;
        lock (_hostLog)
        {
            _hostLog.AppendLine(line);
        }
    }

    private string ConnectionString => ThrowawayDatabase.For(_dbName);

    private async Task<string> CreateUserAsync(string userName)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var name = $"{userName}_{suffix}";
        await TestUsers.CreateAsync(ConnectionString, name, Password);
        return name;
    }

    private async Task<string> LoginAsync(string userName)
    {
        var login = await _client.PostAsync(
            $"{_baseUrl}/api/v1/auth/login",
            Json(new { userName, password = Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var accessToken = loginDoc.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(accessToken));
        return accessToken!;
    }

    private async Task GrantAuditReadAsync(string userName) =>
        await TestPermissionGrant.GrantToUserByUserNameAsync(
            ConnectionString, userName, PermissionCodes.PlatformAuditRead);

    private async Task SetBranchScopeAsync(string userName, Guid branchId)
    {
        await using var db = TestPermissionGrant.CreateDb(ConnectionString);
        var user = await db.Users.SingleAsync(u => u.UserName == userName);
        db.UserBranchScopes.Add(new UserBranchScope
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            BranchId = branchId,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task SetCompanyWideAsync(string userName)
    {
        await using var db = TestPermissionGrant.CreateDb(ConnectionString);
        await db.Users
            .Where(u => u.UserName == userName)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.IsCompanyWide, true));
    }

    private async Task SeedAuditRowAsync(
        string actorId, string action, string? branchId, DateTimeOffset occurredAt)
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            OccurredAt = occurredAt,
            ActorType = "User",
            ActorId = actorId,
            Action = action,
            EntityType = "TestEntity",
            EntityId = $"entity-{actorId}",
            BranchId = branchId,
        });
        await db.SaveChangesAsync();
    }

    private async Task<HttpResponseMessage> GetAuditAsync(string? token, string queryString)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/api/v1/audit?{queryString}");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await _client.SendAsync(request);
    }

    private static string UniqueActor(string tag) => $"{tag}-{Guid.NewGuid():N}";

    [Fact]
    public async Task PLT_045_Http_AuditSearch_Unauthenticated_Returns401()
    {
        var response = await GetAuditAsync(token: null, "actorId=anyone");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PLT_045_Http_AuditSearch_WithoutPermission_Returns403()
    {
        var userName = await CreateUserAsync("audit_noperm");
        var token = await LoginAsync(userName);

        var response = await GetAuditAsync(token, "actorId=anyone");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task PLT_041_Http_AuditSearch_WithPermission_ReturnsBranchScopedRows()
    {
        var userName = await CreateUserAsync("audit_scoped");
        await GrantAuditReadAsync(userName);
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        await SetBranchScopeAsync(userName, branchA);
        var token = await LoginAsync(userName);

        var actor = UniqueActor("httpscope");
        var now = DateTimeOffset.UtcNow;
        await SeedAuditRowAsync(actor, "plt041.http", branchA.ToString(), now);
        await SeedAuditRowAsync(actor, "plt041.http", branchB.ToString(), now);
        await SeedAuditRowAsync(actor, "plt041.http", branchId: null, now);

        var response = await GetAuditAsync(token, $"actorId={actor}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("totalCount").GetInt32());
        var items = doc.RootElement.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal(branchA.ToString(), items[0].GetProperty("branchId").GetString());
    }

    [Fact]
    public async Task BRN_012_Http_AuditSearch_ForeignBranchFilter_Returns404()
    {
        var userName = await CreateUserAsync("audit_foreign");
        await GrantAuditReadAsync(userName);
        var branchA = Guid.NewGuid();
        var branchB = Guid.NewGuid();
        await SetBranchScopeAsync(userName, branchA);
        var token = await LoginAsync(userName);

        var actor = UniqueActor("httpforeign");
        await SeedAuditRowAsync(actor, "brn012.http", branchB.ToString(), DateTimeOffset.UtcNow);

        var response = await GetAuditAsync(token, $"actorId={actor}&branchId={branchB}");

        // BRN-012: outside-scope branch filter → 404 ProblemDetails, not 500,
        // and the row's existence is never disclosed beyond the status.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("not_found", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PLT_076_Http_AuditSearch_PagingAndTotalCount()
    {
        var userName = await CreateUserAsync("audit_paging");
        await GrantAuditReadAsync(userName);
        await SetCompanyWideAsync(userName);
        var token = await LoginAsync(userName);

        var actor = UniqueActor("httppaging");
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 5; i++)
        {
            await SeedAuditRowAsync(actor, "plt076.http", branchId: null, now.AddMinutes(-i));
        }

        var response = await GetAuditAsync(token, $"actorId={actor}&page=2&pageSize=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(5, doc.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("page").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task PLT_041_Http_AuditSearch_InvalidRange_Returns400()
    {
        var userName = await CreateUserAsync("audit_badreq");
        await GrantAuditReadAsync(userName);
        var token = await LoginAsync(userName);

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("o"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("o"));

        var badRange = await GetAuditAsync(token, $"from={from}&to={to}");
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);
        using (var doc = JsonDocument.Parse(await badRange.Content.ReadAsStringAsync()))
        {
            Assert.Equal("validation_failed", doc.RootElement.GetProperty("code").GetString());
        }

        var badPage = await GetAuditAsync(token, "page=0");
        Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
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
