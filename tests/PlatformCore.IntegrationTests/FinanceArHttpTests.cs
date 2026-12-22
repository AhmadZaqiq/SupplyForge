using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// FIN-HTTP (B-12 Option B): Finance AR HTTP surface against the real Host
/// process on a throwaway database (same pattern as
/// NotificationDeliveryHttpTests; no Mvc.Testing package). Requirement IDs
/// in every test name (NFR-051). INC1: invoice reads (FIN-020/022, BRN-012).
/// </summary>
public sealed class FinanceArHttpTests : IAsyncLifetime
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private Process? _host;
    private string _baseUrl = string.Empty;
    private string _dbName = string.Empty;
    private readonly StringBuilder _hostLog = new();

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PlatFinArHttp");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);

        // The cloned template predates the file-only AR migrations (never
        // applied to the dev DB), so apply Finance migrations to this
        // throwaway copy only (the Host then sees CustomerInvoice etc.).
        var migrateOptions = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .Options;
        await using (var migrateDb = new FinanceDbContext(migrateOptions, SystemBranchScope.Create()))
        {
            await migrateDb.Database.MigrateAsync();
        }

        var connectionString = ThrowawayDatabase.For(_dbName);
        var dll = FindHostDll();
        var hostDir = Path.GetDirectoryName(dll)!;
        _baseUrl = $"http://127.0.0.1:{GetFreePort()}";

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

        await ThrowawayDatabase.DropAsync(_dbName);
    }

    // ---- INC1: invoice reads (FIN-020/022, BRN-012) ----

    [Fact]
    public async Task FIN_020_Http_AdminCanListAndGetInvoice()
    {
        var (token, _) = await CreateReaderUserAsync(companyWide: true);
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = await SeedInvoiceAsync(branchId, customerId, 100m, CustomerInvoiceStatus.Issued);

        var list = await GetWithBearerAsync(
            $"/api/v1/finance/customer-invoices?customerId={customerId}", token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);

        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        // NFR-023: list endpoint returns a PagedResult envelope (items/totalCount/page/pageSize),
        // not a bare array (ADR-006 §3 / NFR-023 require pagination; old shape was wrong).
        var page = listDoc.RootElement;
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(20, page.GetProperty("pageSize").GetInt32()); // default page size
        Assert.Equal(1, page.GetProperty("totalCount").GetInt32());
        var rows = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(rows, r => r.GetProperty("id").GetGuid() == invoice.Id);
        Assert.All(rows, r => Assert.Equal(customerId, r.GetProperty("customerId").GetGuid()));

        var detail = await GetWithBearerAsync($"/api/v1/finance/customer-invoices/{invoice.Id}", token);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);

        using var detailDoc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var root = detailDoc.RootElement;
        Assert.Equal(invoice.Id, root.GetProperty("invoice").GetProperty("id").GetGuid());
        Assert.Equal(100m, root.GetProperty("openBalance").GetDecimal());
        Assert.Equal(0m, root.GetProperty("allocatedTotal").GetDecimal());
    }

    [Fact]
    public async Task NFR_023_Finance_Http_ListDefault20_AndMaxRejected400()
    {
        var (token, _) = await CreateReaderUserAsync(companyWide: true);
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await SeedInvoiceAsync(branchId, customerId, 100m, CustomerInvoiceStatus.Issued);

        // default page size = 20 (NFR-023 / ADR-006 recommendation).
        var def = await GetWithBearerAsync($"/api/v1/finance/customer-invoices?customerId={customerId}", token);
        Assert.Equal(HttpStatusCode.OK, def.StatusCode);
        using var defDoc = JsonDocument.Parse(await def.Content.ReadAsStringAsync());
        Assert.Equal(20, defDoc.RootElement.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, defDoc.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, defDoc.RootElement.GetProperty("items").GetArrayLength());

        // pageSize above the server-side max (100) → 400 validation_failed.
        var tooBig = await GetWithBearerAsync(
            $"/api/v1/finance/customer-invoices?customerId={customerId}&pageSize=101", token);
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        using var bigDoc = JsonDocument.Parse(await tooBig.Content.ReadAsStringAsync());
        Assert.Equal("validation_failed", bigDoc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task FIN_020_Http_ForeignBranchInvoice_Returns404_BRN012()
    {
        var ownBranch = Guid.NewGuid();
        var foreignBranch = Guid.NewGuid();
        var (token, _) = await CreateReaderUserAsync(branchId: ownBranch);
        var invoice = await SeedInvoiceAsync(
            foreignBranch, Guid.NewGuid(), 100m, CustomerInvoiceStatus.Issued);

        var response = await GetWithBearerAsync(
            $"/api/v1/finance/customer-invoices/{invoice.Id}", token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task FIN_020_Http_Anonymous401_AndNonReader403()
    {
        var anonymous = await _client.GetAsync(_baseUrl + "/api/v1/finance/customer-invoices");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var (token, _) = await CreateReaderUserAsync(companyWide: true, grantRead: false);
        var forbidden = await GetWithBearerAsync("/api/v1/finance/customer-invoices", token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    // ---- INC2: payments (FIN-030 incl. reversal, FIN-047) ----

    [Fact]
    public async Task FIN_030_Http_RecordThenAllocate_HappyFlow()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = await SeedInvoiceAsync(branchId, customerId, 100m, CustomerInvoiceStatus.Issued);
        var (token, _) = await CreateFinanceUserAsync(
            companyWide: true,
            "finance.payment.record", "finance.payment.allocate", "finance.customerinvoice.read");

        var recorded = await PostWithBearerAsync(
            "/api/v1/finance/customer-payments", token,
            new
            {
                customerId,
                recordingBranchId = branchId,
                method = "Transfer",
                reference = "TXN-INC2-1",
                amount = 100m,
            },
            $"finhttp-inc2-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Created, recorded.StatusCode);
        using var recordedDoc = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var paymentId = recordedDoc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(100m, recordedDoc.RootElement.GetProperty("unallocatedAmount").GetDecimal());

        var allocated = await PostWithBearerAsync(
            $"/api/v1/finance/customer-payments/{paymentId}/allocations", token,
            new
            {
                allocations = new[]
                {
                    new { customerInvoiceId = invoice.Id, amount = 60m },
                },
            },
            $"finhttp-inc2-alloc-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, allocated.StatusCode);

        var detail = await GetWithBearerAsync($"/api/v1/finance/customer-invoices/{invoice.Id}", token);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var detailDoc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal(60m, detailDoc.RootElement.GetProperty("allocatedTotal").GetDecimal());
        Assert.Equal(40m, detailDoc.RootElement.GetProperty("openBalance").GetDecimal());
        Assert.Equal(
            "PartiallyPaid",
            detailDoc.RootElement.GetProperty("invoice").GetProperty("status").GetString());
    }

    [Fact]
    public async Task FIN_030_Http_Record_IdempotentReplay_SameKeySamePayload()
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var (token, _) = await CreateFinanceUserAsync(companyWide: true, "finance.payment.record");
        var key = $"finhttp-inc2-replay-{Guid.NewGuid():N}";
        var body = new
        {
            customerId,
            recordingBranchId = branchId,
            method = "Transfer",
            reference = "TXN-REPLAY-1",
            amount = 42m,
            // Stable date: the endpoint defaults an omitted date to UtcNow,
            // which would change the idempotency payload hash on retry.
            paymentDate = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero),
        };

        var first = await PostWithBearerAsync("/api/v1/finance/customer-payments", token, body, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstId = firstDoc.RootElement.GetProperty("id").GetGuid();

        var second = await PostWithBearerAsync("/api/v1/finance/customer-payments", token, body, key);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        using var secondDoc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(firstId, secondDoc.RootElement.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task FIN_030_Http_MissingIdempotencyKey_Returns400()
    {
        var (token, _) = await CreateFinanceUserAsync(companyWide: true, "finance.payment.record");

        var response = await PostWithBearerAsync(
            "/api/v1/finance/customer-payments", token,
            new
            {
                customerId = Guid.NewGuid(),
                recordingBranchId = Guid.NewGuid(),
                method = "Transfer",
                reference = "TXN-NOKEY",
                amount = 1m,
            },
            idempotencyKey: null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task FIN_030_Http_ReversePayment_StateIdempotent()
    {
        var branchId = Guid.NewGuid();
        var (token, _) = await CreateFinanceUserAsync(companyWide: true, "finance.payment.record");

        var recorded = await PostWithBearerAsync(
            "/api/v1/finance/customer-payments", token,
            new
            {
                customerId = Guid.NewGuid(),
                recordingBranchId = branchId,
                method = "Transfer",
                reference = "TXN-REV-1",
                amount = 10m,
            },
            $"finhttp-inc2-rev-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Created, recorded.StatusCode);
        using var recordedDoc = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var paymentId = recordedDoc.RootElement.GetProperty("id").GetGuid();

        for (var i = 0; i < 2; i++)
        {
            var reversed = await PostWithBearerAsync(
                $"/api/v1/finance/customer-payments/{paymentId}/reverse", token,
                new { reason = "duplicate bank transfer" },
                $"finhttp-inc2-rev2-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.OK, reversed.StatusCode);
            using var reversedDoc = JsonDocument.Parse(await reversed.Content.ReadAsStringAsync());
            Assert.Equal("Reversed", reversedDoc.RootElement.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task FIN_047_Http_CrossBranchAllocate_WithoutCrossBranch_Forbidden()
    {
        var recordingBranch = Guid.NewGuid();
        var invoiceBranch = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = await SeedInvoiceAsync(invoiceBranch, customerId, 100m, CustomerInvoiceStatus.Issued);
        // Company-wide + allocate, but deliberately NO finance.payment.cross_branch.
        var (token, _) = await CreateFinanceUserAsync(
            companyWide: true, "finance.payment.record", "finance.payment.allocate");

        var recorded = await PostWithBearerAsync(
            "/api/v1/finance/customer-payments", token,
            new
            {
                customerId,
                recordingBranchId = recordingBranch,
                method = "Transfer",
                reference = "TXN-XBR-1",
                amount = 100m,
            },
            $"finhttp-inc2-xbr-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Created, recorded.StatusCode);
        using var recordedDoc = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var paymentId = recordedDoc.RootElement.GetProperty("id").GetGuid();

        var allocated = await PostWithBearerAsync(
            $"/api/v1/finance/customer-payments/{paymentId}/allocations", token,
            new
            {
                allocations = new[]
                {
                    new { customerInvoiceId = invoice.Id, amount = 10m },
                },
            },
            $"finhttp-inc2-xbr2-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Forbidden, allocated.StatusCode);
        var body = await allocated.Content.ReadAsStringAsync();
        Assert.Contains("cross_branch", body);
    }

    // ---- INC3: credit notes (FIN-025, FIN-CALC-13, BRN-012) ----

    private string NoteKey() => $"finhttp-inc3-{Guid.NewGuid():N}";

    private async Task<(string Token, CustomerInvoice Invoice, Guid BranchId, Guid CustomerId)>
        SetupCreditFlowUserAsync(decimal invoiceTotal = 100m)
    {
        var branchId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var invoice = await SeedInvoiceAsync(
            branchId, customerId, invoiceTotal, CustomerInvoiceStatus.Issued);
        var (token, _) = await CreateFinanceUserAsync(
            companyWide: true,
            "finance.payment.record", "finance.payment.allocate",
            "finance.creditnote.create", "finance.creditnote.apply",
            "finance.creditnote.void", "finance.customerinvoice.read",
            "finance.customercreditnote.read");
        return (token, invoice, branchId, customerId);
    }

    [Fact]
    public async Task FIN_025_Http_CreateApply_FlipsInvoiceToPaid()
    {
        var (token, invoice, branchId, customerId) = await SetupCreditFlowUserAsync();

        // Pay 60 of 100 → PartiallyPaid, open balance 40.
        var recorded = await PostWithBearerAsync(
            "/api/v1/finance/customer-payments", token,
            new
            {
                customerId,
                recordingBranchId = branchId,
                method = "Transfer",
                reference = "TXN-CN-FLOW",
                amount = 60m,
            },
            NoteKey());
        Assert.Equal(HttpStatusCode.Created, recorded.StatusCode);
        using var recordedDoc = JsonDocument.Parse(await recorded.Content.ReadAsStringAsync());
        var paymentId = recordedDoc.RootElement.GetProperty("id").GetGuid();

        var allocated = await PostWithBearerAsync(
            $"/api/v1/finance/customer-payments/{paymentId}/allocations", token,
            new
            {
                allocations = new[] { new { customerInvoiceId = invoice.Id, amount = 60m } },
            },
            NoteKey());
        Assert.Equal(HttpStatusCode.OK, allocated.StatusCode);

        // Credit note 40 → create Draft, apply → invoice Paid (amendment).
        var created = await PostWithBearerAsync(
            "/api/v1/finance/customer-credit-notes", token,
            new
            {
                customerInvoiceId = invoice.Id,
                noteNumber = $"CN-{Guid.NewGuid():N}"[..12],
                amount = 40m,
                reason = "damaged goods",
            },
            NoteKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var noteId = createdDoc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("Draft", createdDoc.RootElement.GetProperty("status").GetString());

        var applied = await PostWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes/{noteId}/apply", token,
            new { }, NoteKey());
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        using var appliedDoc = JsonDocument.Parse(await applied.Content.ReadAsStringAsync());
        Assert.Equal("Applied", appliedDoc.RootElement.GetProperty("status").GetString());

        var detail = await GetWithBearerAsync($"/api/v1/finance/customer-invoices/{invoice.Id}", token);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var detailDoc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal(
            "Paid",
            detailDoc.RootElement.GetProperty("invoice").GetProperty("status").GetString());
        Assert.Equal(0m, detailDoc.RootElement.GetProperty("openBalance").GetDecimal());
        Assert.Equal(40m, detailDoc.RootElement.GetProperty("appliedCreditNotesTotal").GetDecimal());
    }

    [Fact]
    public async Task FIN_025_Http_VoidWouldReopenPaid_Blocked409()
    {
        var (token, invoice, _, _) = await SetupCreditFlowUserAsync();

        var created = await PostWithBearerAsync(
            "/api/v1/finance/customer-credit-notes", token,
            new
            {
                customerInvoiceId = invoice.Id,
                noteNumber = $"CN-{Guid.NewGuid():N}"[..12],
                amount = 100m,
                reason = "full return",
            },
            NoteKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var noteId = createdDoc.RootElement.GetProperty("id").GetGuid();

        var applied = await PostWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes/{noteId}/apply", token,
            new { }, NoteKey());
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

        // Invoice is now Paid; voiding would reopen it → blocked (Register).
        var voided = await PostWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes/{noteId}/void", token,
            new { reason = "issued in error" }, NoteKey());
        Assert.Equal(HttpStatusCode.Conflict, voided.StatusCode);
    }

    [Fact]
    public async Task FIN_025_Http_ApplyExceedingOpenBalance_Rejected409()
    {
        var (token, invoice, _, _) = await SetupCreditFlowUserAsync();

        var created = await PostWithBearerAsync(
            "/api/v1/finance/customer-credit-notes", token,
            new
            {
                customerInvoiceId = invoice.Id,
                noteNumber = $"CN-{Guid.NewGuid():N}"[..12],
                amount = 150m,
                reason = "oversized credit",
            },
            NoteKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var noteId = createdDoc.RootElement.GetProperty("id").GetGuid();

        var applied = await PostWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes/{noteId}/apply", token,
            new { }, NoteKey());
        Assert.Equal(HttpStatusCode.Conflict, applied.StatusCode);
    }

    [Fact]
    public async Task FIN_025_Http_GetList_AndForeignBranch404()
    {
        var (token, invoice, branchId, _) = await SetupCreditFlowUserAsync();

        var created = await PostWithBearerAsync(
            "/api/v1/finance/customer-credit-notes", token,
            new
            {
                customerInvoiceId = invoice.Id,
                noteNumber = $"CN-{Guid.NewGuid():N}"[..12],
                amount = 5m,
                reason = "goodwill",
            },
            NoteKey());
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var noteId = createdDoc.RootElement.GetProperty("id").GetGuid();

        var list = await GetWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes?customerInvoiceId={invoice.Id}", token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        // NFR-023: paged envelope (was a bare array).
        Assert.Equal(1, listDoc.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Contains(
            listDoc.RootElement.GetProperty("items").EnumerateArray(),
            n => n.GetProperty("id").GetGuid() == noteId);

        var single = await GetWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes/{noteId}", token);
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);

        // A user with no access to the note's branch sees 404 (BRN-012):
        // companyWide=false and no UserBranchScope rows → filter hides it.
        var (scopedToken, _) = await CreateFinanceUserAsync(
            companyWide: false, "finance.customercreditnote.read");
        var scoped = await GetWithBearerAsync(
            $"/api/v1/finance/customer-credit-notes/{noteId}", scopedToken);
        Assert.Equal(HttpStatusCode.NotFound, scoped.StatusCode);
    }

    [Fact]
    public async Task FIN_025_Http_Create_MissingIdempotencyKey_400()
    {
        var (token, invoice, _, _) = await SetupCreditFlowUserAsync();

        var response = await PostWithBearerAsync(
            "/api/v1/finance/customer-credit-notes", token,
            new
            {
                customerInvoiceId = invoice.Id,
                noteNumber = $"CN-{Guid.NewGuid():N}"[..12],
                amount = 1m,
                reason = "no key",
            },
            idempotencyKey: null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---- helpers ----

    private async Task<CustomerInvoice> SeedInvoiceAsync(
        Guid branchId, Guid customerId, decimal total, CustomerInvoiceStatus status)
    {
        var connectionString = ThrowawayDatabase.For(_dbName);
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(connectionString, sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .Options;

        await using var db = new FinanceDbContext(options, SystemBranchScope.Create());
        var invoice = new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..20],
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = customerId,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            Subtotal = total,
            TotalAmount = total,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.CustomerInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice;
    }

    private async Task<(string Token, string UserName)> CreateReaderUserAsync(
        bool companyWide = false,
        Guid? branchId = null,
        bool grantRead = true)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var userName = $"finar_{suffix}";
        var connectionString = ThrowawayDatabase.For(_dbName);
        var userId = await TestUsers.CreateAsync(connectionString, userName, "Passw0rd!x", "Finance AR");

        await using (var db = TestPermissionGrant.CreateDb(connectionString))
        {
            var user = await db.Users.FirstAsync(u => u.Id == userId);
            user.IsCompanyWide = companyWide;
            await db.SaveChangesAsync();

            if (branchId is { } bid)
            {
                db.UserBranchScopes.Add(new SupplyForge.PlatformCore.Domain.UserBranchScope
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    BranchId = bid,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
            }
        }

        if (grantRead)
        {
            await TestPermissionGrant.GrantToUserByUserNameAsync(
                connectionString, userName, "finance.customerinvoice.read");
        }

        var login = await _client.PostAsync(
            $"{_baseUrl}/api/v1/auth/login",
            Json(new { userName, password = "Passw0rd!x" }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var token = loginDoc.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return (token!, userName);
    }

    private async Task<(string Token, string UserName)> CreateFinanceUserAsync(
        bool companyWide,
        params string[] permissionCodes)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var userName = $"finar_{suffix}";
        var connectionString = ThrowawayDatabase.For(_dbName);
        var userId = await TestUsers.CreateAsync(connectionString, userName, "Passw0rd!x", "Finance AR");

        await using (var db = TestPermissionGrant.CreateDb(connectionString))
        {
            var user = await db.Users.FirstAsync(u => u.Id == userId);
            user.IsCompanyWide = companyWide;
            await db.SaveChangesAsync();
        }

        foreach (var code in permissionCodes)
        {
            await TestPermissionGrant.GrantToUserByUserNameAsync(connectionString, userName, code);
        }

        var login = await _client.PostAsync(
            $"{_baseUrl}/api/v1/auth/login",
            Json(new { userName, password = "Passw0rd!x" }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var token = loginDoc.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return (token!, userName);
    }

    private async Task<HttpResponseMessage> PostWithBearerAsync(
        string path, string token, object body, string? idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        request.Content = Json(body);
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> GetWithBearerAsync(string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request);
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private void AppendHostLog(string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_hostLog)
        {
            _hostLog.AppendLine(line);
        }
    }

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

        throw new InvalidOperationException("SupplyForge.Host.dll not found (build the Host first).");
    }
}
