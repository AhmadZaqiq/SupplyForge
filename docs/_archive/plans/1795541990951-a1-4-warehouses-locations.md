# A1-4 Plan: Warehouses + Locations

## Quota Status
`scripts/quota-status.sh` cannot be run outside an OpenCode session (requires `opencode api GET /api/experimental/usage/limits`). Per HANDOFF.md §11, on this machine it exits **3 (UNKNOWN)** — no Go meters, no Console budgets. Fallback trigger is a usage-limit response from the provider (HTTP 429 / "usage limit" error). No number is guessed.

---

## Scope (A1-4 only)

**Requirements** (from `docs/prd/INDEX.md` A1 slice → `05-02-master-data-MD.md`, `06a-global-invariants-location-negative-stock.md`, `02b-users-roles-branches.md`):
- **MD-040 (P1A)** Warehouse + `BranchId`
- **MD-041 (P1A)** Locations; types **Receiving, Quarantine, Storage, Returns, Staging** (D-16)
- **MD-042 (P1A)** Block location; no deactivate while holding stock
- **BRN-001…010** Branch scope rules (read/write/search/list/reports/exports/background jobs)
- **BRN-011…014** 404/403 policy (foreign-branch → 404; in-scope wrong function → 403; unauth → 401)
- **DM-1** `BranchId` on branch-owned tables; Company singleton without `CompanyId`
- **MOD-1** Master Data owns its tables; cross-module via contracts
- **MOD-10** Architecture tests extended for new module graph
- **§6.2** Location eligibility matrix (Storage=on-hand+available, Staging=on-hand only, Receiving/Quarantine/Returns=on-hand only, blocked Storage subtracted once)
- **DM-3** Surrogate keys = Guid (owner accepted PA-18, Decision Register)
- **DM-5** Status codes as strings; transitions tested
- **PLT-075 / MD rules** Deactivate not delete; FKs = `Restrict`

**Out of scope for A1-4**: HTTP endpoints (no Master Data permission codes exist yet — PLT-022), MD-043 capacity (P3), block-location workflow logic (INV-030… arrives later in A1-7), wiring `CanArchive` to real on-hand (A1-5).

---

## 1. Branch-Isolation Mechanism (MUST DO FIRST)

This is the **first branch-owned entity** in Master Data (Warehouse, Location). A reusable, testable isolation mechanism is required before any entity code.

### 1.1 `ICurrentBranchScope` (PlatformCore.Contracts)

```csharp
// SupplyForge.PlatformCore.Contracts/Security/ICurrentBranchScope.cs
public interface ICurrentBranchScope
{
    /// <summary>Current branch id for the request, or null if company-wide scope.</summary>
    Guid? BranchId { get; }
    /// <summary>True when the caller has company-wide permission for the current action.</summary>
    bool IsCompanyWide { get; }
}
```

- **Lives in `PlatformCore.Contracts`** (leaf assembly, ADR-001) so all modules can depend on it without cycles.
- **Implementation in PlatformCore.Infrastructure** (or Host) resolves from JWT claims / `UserBranchScope` table.
- **Scopes**: per-request (HTTP), per-background-job (explicit), per-test (test double).

### 1.2 Global Query Filter in `MasterDataDbContext`

```csharp
// In MasterDataDbContext.OnModelCreating, for each branch-owned entity:
modelBuilder.Entity<Warehouse>(e =>
{
    // ... other config ...
    e.HasQueryFilter(w => EF.Property<Guid?>(w, "BranchId") == null 
        || _currentBranchScope.IsCompanyWide 
        || EF.Property<Guid?>(w, "BranchId") == _currentBranchScope.BranchId);
});
```

- Filter applies to **all** branch-owned entities (Warehouse, Location, future StockBalance, StockMovement, etc.).
- `_currentBranchScope` injected via constructor (scoped service).
- `IsCompanyWide` bypasses filter for company-wide permissions (BRN-001 exception).

### 1.3 Architecture Test: `MOD_010_BranchOwnedEntitiesHaveGlobalQueryFilter`

```csharp
// tests/ArchitectureTests/BranchIsolationTests.cs
[Fact]
public void MOD_010_BranchOwnedEntitiesHaveGlobalQueryFilter()
{
    var masterDataDbContext = typeof(MasterDataDbContext);
    var entityTypes = masterDataDbContext.Model.GetEntityTypes()
        .Where(et => et.ClrType.GetProperties().Any(p => p.Name == "BranchId" && p.PropertyType == typeof(Guid)))
        .ToList();

    foreach (var entityType in entityTypes)
    {
        var queryFilter = entityType.GetQueryFilter();
        Assert.NotNull(queryFilter) 
            $"Entity {entityType.ClrType.Name} has BranchId but no global query filter (MOD-10, BRN-001).";
        
        // Verify filter references ICurrentBranchScope (expression tree inspection)
        // Simplified: assert the filter expression contains BranchId comparison
    }
}
```

- **Fails if any entity with `BranchId` property lacks a global query filter**.
- Runs in `ArchitectureTests` project (no DB needed, reflection-only).
- Extends MOD-10: architecture tests grow with module graph (A1-1 precedent).

### 1.4 Integration Test Harness for Branch Isolation

Add to `tests/MasterData.IntegrationTests/ThrowawayDatabase.cs`:
- Helper to create `MasterDataDbContext` with a **test double** `ICurrentBranchScope` set to a specific `BranchId`.
- Helper to create context with `IsCompanyWide = true`.

---

## 2. Domain Entities (MasterData.Domain)

### 2.1 `Warehouse.cs`

```csharp
// SupplyForge.MasterData.Domain/Warehouse.cs
public class Warehouse
{
    public Guid Id { get; set; }                          // DM-3: Guid (PA-18)
    public Guid BranchId { get; set; }                    // DM-1: branch-owned
    public string Code { get; set; } = string.Empty;      // Human code, unique per branch
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;            // DM-5: deactivate not delete
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>(); // DM-7
    
    // Navigation
    public ICollection<Location> Locations { get; set; } = new List<Location>();
}
```

### 2.2 `LocationType.cs` (enum-like, DM-5)

```csharp
// SupplyForge.MasterData.Domain/LocationType.cs
public static class LocationType
{
    public const string Receiving = "Receiving";
    public const string Quarantine = "Quarantine";
    public const string Storage = "Storage";
    public const string Returns = "Returns";
    public const string Staging = "Staging";
    public static readonly IReadOnlySet<string> All = new HashSet<string>
        { Receiving, Quarantine, Storage, Returns, Staging };
}
```

### 2.3 `Location.cs`

```csharp
// SupplyForge.MasterData.Domain/Location.cs
public class Location
{
    public Guid Id { get; set; }
    public Guid WarehouseId { get; set; }                 // FK to Warehouse
    public string Type { get; set; } = string.Empty;      // DM-5: LocationType values
    public string Code { get; set; } = string.Empty;      // Unique per warehouse
    public string Name { get; set; } = string.Empty;
    public bool IsBlocked { get; set; } = false;          // MD-042: block location
    public bool IsActive { get; set; } = true;            // Deactivate not delete
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
    
    // Navigation
    public Warehouse Warehouse { get; set; } = null!;
}
```

### 2.4 `WarehouseStatus` / `LocationStatus` (optional, DM-5)

Not required by PRD (no status codes listed for Warehouse/Location beyond Active/Inactive). Use `IsActive` bool per A1-1/2/3 pattern. If status codes needed later, add string `Status` then.

---

## 3. Database Schema (Migration)

### 3.1 Tables

| Table | Schema | Purpose |
|-------|--------|---------|
| `master_data.Warehouse` | Branch-owned | MD-040 |
| `master_data.Location` | Branch-owned (via Warehouse) | MD-041, MD-042 |

### 3.2 `Warehouse` Columns

| Column | Type | Constraints |
|--------|------|-------------|
| `Id` | `uniqueidentifier` | PK, NOT NULL |
| `BranchId` | `uniqueidentifier` | NOT NULL, FK → `master_data.Branch.Id` |
| `Code` | `nvarchar(30)` | NOT NULL, Unique per branch (`IX_Warehouse_BranchId_Code`) |
| `Name` | `nvarchar(100)` | NOT NULL |
| `IsActive` | `bit` | NOT NULL, DEFAULT 1 |
| `CreatedAt` | `datetimeoffset` | NOT NULL |
| `UpdatedAt` | `datetimeoffset` | NULL |
| `RowVersion` | `rowversion` | NOT NULL (optimistic concurrency, DM-7) |

### 3.3 `Location` Columns

| Column | Type | Constraints |
|--------|------|-------------|
| `Id` | `uniqueidentifier` | PK, NOT NULL |
| `WarehouseId` | `uniqueidentifier` | NOT NULL, FK → `master_data.Warehouse.Id` |
| `Type` | `nvarchar(20)` | NOT NULL, CHECK ∈ (Receiving, Quarantine, Storage, Returns, Staging) |
| `Code` | `nvarchar(30)` | NOT NULL, Unique per warehouse (`IX_Location_WarehouseId_Code`) |
| `Name` | `nvarchar(100)` | NOT NULL |
| `IsBlocked` | `bit` | NOT NULL, DEFAULT 0 |
| `IsActive` | `bit` | NOT NULL, DEFAULT 1 |
| `CreatedAt` | `datetimeoffset` | NOT NULL |
| `UpdatedAt` | `datetimeoffset` | NULL |
| `RowVersion` | `rowversion` | NOT NULL |

### 3.4 Indexes

| Index | Table | Columns | Type |
|-------|-------|---------|------|
| `IX_Warehouse_BranchId_Code` | Warehouse | `BranchId, Code` | Unique, filtered `IsActive = 1` (deactivated codes reusable) |
| `IX_Warehouse_BranchId` | Warehouse | `BranchId` | Non-unique (EF convention; leftmost of composite) |
| `IX_Location_WarehouseId_Code` | Location | `WarehouseId, Code` | Unique, filtered `IsActive = 1` |
| `IX_Location_WarehouseId` | Location | `WarehouseId` | Non-unique (EF convention) |
| `IX_Location_Type` | Location | `Type` | Non-unique (query by type for eligibility) |

### 3.5 Check Constraints

| Constraint | Table | Expression |
|------------|-------|------------|
| `CK_Location_Type_Valid` | Location | `[Type] IN ('Receiving','Quarantine','Storage','Returns','Staging')` |
| `CK_Location_IsBlocked_NotActive` | Location | `([IsBlocked] = 0 OR [IsActive] = 0)` — blocked location must be inactive (MD-042: no deactivate while holding stock; enforce at domain level, schema guard optional) |

### 3.6 Foreign Keys (all `Restrict`)

- `Warehouse.BranchId` → `Branch.Id` (`Restrict`)
- `Location.WarehouseId` → `Warehouse.Id` (`Restrict`)

---

## 4. DbContext Changes (`MasterDataDbContext`)

Add to `OnModelCreating`:

```csharp
// Warehouse
modelBuilder.Entity<Warehouse>(e =>
{
    e.ToTable("Warehouse");
    e.HasKey(x => x.Id);
    e.Property(x => x.Code).HasMaxLength(30).IsRequired();
    e.Property(x => x.Name).HasMaxLength(100).IsRequired();
    e.HasIndex(x => new { x.BranchId, x.Code }).IsUnique().HasFilter("[IsActive] = 1");
    e.HasOne(x => x.Branch).WithMany().HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Restrict);
    
    // Global query filter (BRN-001, MOD-10)
    e.HasQueryFilter(w => _currentBranchScope.IsCompanyWide 
        || w.BranchId == _currentBranchScope.BranchId);
    
    e.Property(x => x.RowVersion).IsRowVersion();
});

// Location
modelBuilder.Entity<Location>(e =>
{
    e.ToTable("Location", t =>
    {
        t.HasCheckConstraint("CK_Location_Type_Valid", 
            "[Type] IN ('Receiving','Quarantine','Storage','Returns','Staging')");
    });
    e.HasKey(x => x.Id);
    e.Property(x => x.Type).HasMaxLength(20).IsRequired();
    e.Property(x => x.Code).HasMaxLength(30).IsRequired();
    e.Property(x => x.Name).HasMaxLength(100).IsRequired();
    e.HasIndex(x => new { x.WarehouseId, x.Code }).IsUnique().HasFilter("[IsActive] = 1");
    e.HasIndex(x => x.Type); // For eligibility queries
    e.HasOne(x => x.Warehouse).WithMany(x => x.Locations).HasForeignKey(x => x.WarehouseId).OnDelete(DeleteBehavior.Restrict);
    
    // Global query filter via Warehouse.BranchId (transitive)
    e.HasQueryFilter(l => _currentBranchScope.IsCompanyWide 
        || l.Warehouse.BranchId == _currentBranchScope.BranchId);
    
    e.Property(x => x.RowVersion).IsRowVersion();
});
```

- `_currentBranchScope` is a constructor-injected `ICurrentBranchScope` (scoped service).
- Filter on `Location` uses transitive `Warehouse.BranchId` — EF Core translates this correctly.

---

## 5. Tests (NFR-051: requirement ID in every test name)

### 5.1 Unit Tests (`tests/MasterData.UnitTests/`)

| Test | Requirement |
|------|-------------|
| `MD_040_Warehouse_HasBranchId_AndGuidKey` | MD-040, DM-1, DM-3 |
| `MD_041_Location_Type_IsOneOfFive_D16` | MD-041, D-16 |
| `MD_041_Location_Type_InvalidValue_RejectedByCheckConstraint` | MD-041, schema CHECK |
| `MD_042_Location_IsBlocked_DefaultsFalse` | MD-042 |
| `MD_042_Location_BlockedWhileHoldingStock_NotAllowed` (domain logic) | MD-042 |
| `MD_040_Warehouse_Code_UniquePerBranch_FilteredIndex` | MD-040, unique filtered |
| `MD_041_Location_Code_UniquePerWarehouse_FilteredIndex` | MD-041, unique filtered |
| `DM_1_WarehouseLocation_HaveBranchId_Transitive` | DM-1 (Location via Warehouse) |
| `DM_5_Warehouse_Location_Status_AsBool_DeactivateNotDelete` | DM-5, MD rules |
| `MIGRATION_A1WarehousesLocations_UpCreatesTablesAndGuards_DownReversesExactly` | Migration boundary |

### 5.2 Integration Tests (`tests/MasterData.IntegrationTests/WarehouseLocationTests.cs`)

All on **throwaway databases** (pattern from `ThrowawayDatabase.cs`).

| Test | Requirement |
|------|-------------|
| `MD_040_Warehouse_PersistsWithBranchId_AndRespectsQueryFilter` | MD-040, BRN-001, BRN-003 |
| `MD_040_Warehouse_ForeignBranch_Returns404_NotFound` | BRN-011, BRN-012 |
| `MD_040_Warehouse_InScope_NoFunctionPerm_Returns403` | BRN-013 |
| `MD_040_Warehouse_CompanyWideScope_BypassesFilter` | BRN-001 exception |
| `MD_041_Location_Type_AllFivePersisted` | MD-041, D-16 |
| `MD_041_Location_Eligibility_StorageAvailable_StagingNot` | §6.2 table (domain logic, no DB) |
| `MD_042_Location_Blocked_NotAvailableForReservation` | MD-042, §6.2 |
| `MD_042_Location_DeactivateWhileHoldingStock_Rejected` | MD-042 (domain rule; StockBalance not yet wired) |
| `BRN_003_ObjectLevel_LoadById_VerifiesOwnership_BeforeReturn` | BRN-003 (ID bypass forbidden) |
| `BRN_006_ListsFilterByEffectiveScope` | BRN-006 |
| `MIGRATION_A1WarehousesLocations_UpCreatesTablesAndGuards_DownReversesExactly` | Migration boundary (13 tables total in master_data after A1-4) |

**Critical**: These are the **first integration tests proving BRN-011..014** (branch isolation + 404/403) with a real branch-owned entity. Previous tests only covered status discrimination (A0). Each test uses a test double `ICurrentBranchScope` set to different `BranchId` values.

### 5.3 Architecture Tests (extended)

- `MOD_010_BranchOwnedEntitiesHaveGlobalQueryFilter` (new, §1.3)
- `MOD_001_ModulesDoNotReferenceOtherModuleImplementations` — add `SupplyForge.MasterData` + `SupplyForge.MasterData.Infrastructure` to module list (already present from A1-1)
- `MOD_005_SharedDoesNotReferenceModules` — unchanged
- `PLT_043_ContractsAreLeaf_NoOutwardReferences` — add `SupplyForge.MasterData.Contracts` (already present)

---

## 6. Migration File

- `dotnet ef migrations add A1WarehousesLocations --project src/Modules/MasterData/SupplyForge.MasterData.Infrastructure --startup-project src/Host/SupplyForge.Host`
- **Never run `dotnet ef database update`** (HANDOFF §9 constraint 1, A1-PROGRESS §3.1)
- Migration file only; tests run against throwaway DBs

---

## 7. Seed Data

**None** (owner answer Q6 in A1-3: no seed rows for master data; data, not schema). Warehouses/Locations are operational data created via future API (A1-7+).

---

## 8. Files to Create / Modify

### New Files
1. `src/Modules/PlatformCore/SupplyForge.PlatformCore.Contracts/Security/ICurrentBranchScope.cs`
2. `src/Modules/PlatformCore/SupplyForge.PlatformCore.Infrastructure/Security/CurrentBranchScopeResolver.cs` (implementation)
3. `src/Modules/MasterData/SupplyForge.MasterData.Domain/Warehouse.cs`
4. `src/Modules/MasterData/SupplyForge.MasterData.Domain/LocationType.cs`
5. `src/Modules/MasterData/SupplyForge.MasterData.Domain/Location.cs`
6. `tests/MasterData.UnitTests/WarehouseLocationTests.cs`
7. `tests/MasterData.IntegrationTests/WarehouseLocationTests.cs`
8. `tests/ArchitectureTests/BranchIsolationTests.cs` (or extend existing)

### Modified Files
1. `src/Modules/MasterData/SupplyForge.MasterData.Infrastructure/Data/MasterDataDbContext.cs` — add `Warehouse`, `Location` DbSets, `OnModelCreating` config, constructor inject `ICurrentBranchScope`
2. `src/Modules/MasterData/SupplyForge.MasterData.Infrastructure/Data/MasterDataDbContextFactory.cs` — pass test double for design-time
3. `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — register `ICurrentBranchScope` implementation (scoped)
4. `tests/MasterData.IntegrationTests/ThrowawayDatabase.cs` — add helpers for `ICurrentBranchScope` test doubles
5. `tests/ArchitectureTests/DependencyDirectionTests.cs` — verify module lists include MasterData (already done A1-1)

### Migration (generated, not committed until approved)
- `src/Modules/MasterData/SupplyForge.MasterData.Infrastructure/Data/Migrations/<timestamp>_A1WarehousesLocations.cs`

---

## 9. Open Questions (Stop and Ask)

| # | Question | Recommendation |
|---|----------|----------------|
| Q1 | `ICurrentBranchScope` implementation: resolve from JWT `branch_id` claim + `UserBranchScope` table, or from a middleware that sets it per request? | JWT claim + `UserBranchScope` validation in middleware; implementation in PlatformCore.Infrastructure |
| Q2 | `Location.Type` CHECK constraint values: use the 5 strings exactly as in D-16, or add a `LocationType` lookup table? | CHECK constraint with 5 strings (simpler, matches PRD "types Receiving, Quarantine, Storage, Returns, Staging") |
| Q3 | Block location (MD-042): enforce "no deactivate while holding stock" at domain level only (throw if `IsActive=false` && `StockBalance > 0`), or also schema trigger? | Domain rule now (A1-5 will have StockBalance); schema CHECK optional but can't reference other tables. Defer trigger. |
| Q4 | Should `Warehouse.Code` uniqueness be per-branch (filtered `IsActive=1`) or global? | Per-branch filtered unique index (matches Branch.Code pattern, deactivated codes reusable) |
| Q5 | `Location.Type` query filter: does it need its own global filter, or is `Warehouse.BranchId` transitive sufficient? | Transitive via `Warehouse.BranchId` sufficient — Location never accessed without Warehouse context in this module |

---

## 10. Acceptance Criteria (A1-4 Gate)

Per `docs/A1-PROGRESS.md` §1 and `11-delivery-plan.md` A1 row:
- [ ] Warehouse + Location tables created with correct schema (BranchId, types, constraints, indexes)
- [ ] Global query filter on all branch-owned entities (Warehouse, Location) via `ICurrentBranchScope`
- [ ] Architecture test `MOD_010_BranchOwnedEntitiesHaveGlobalQueryFilter` passes
- [ ] **Integration tests prove BRN-011..014** with Warehouse/Location (first branch-owned entity)
- [ ] All unit + integration tests pass (throwaway DBs, no dev DB touched)
- [ ] `dotnet build` → 0 errors, 0 warnings
- [ ] `dotnet test` → green (architecture + unit + PlatformCore integration + MasterData integration)
- [ ] `dotnet format --verify-no-changes` → exit 0
- [ ] Migration file generated; `Down` reverses exactly

---

## 11. Next Increments (for context)

- **A1-5**: Inventory ledger + balances (StockBalance, StockMovement, reconciliation job)
- **A1-6**: WAC core (bucket = ProductId+WarehouseId)
- **A1-7**: Documents that post movements (adjustments, transfers, opening import)
- **A1-8**: Availability + replenishment + returns guard
- **A1-9**: Admin user lifecycle (MD-004, BRN-009, BRN-010, PLT-ROLE-3)

---

**Stop and wait for owner approval before any code is written.**