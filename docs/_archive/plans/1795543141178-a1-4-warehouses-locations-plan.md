# A1-4 Plan — Warehouses + Storage Locations (PART 1 only)

Slice: **A1-4** (PRD §11.2 A1 row). Authority: PRD v0.8 + ADR-001…006, 008, 009.
Supersedes `.kilo/plans/1795541990951-a1-4-warehouses-locations.md`.
Reconciliation report: `.kilo/plans/1795543141178-reconciliation-report.md`.

## 0. Owner answers (2026-11-24)

| # | Answer |
|---|---|
| Q-A | **Non-filtered** `Warehouse.Code` unique company-wide. |
| Q-B | Entity/table name **`StorageLocation`**. |
| Q-C | **Approved:** `IsCompanyWide` on `platform.User` in **Part 2**, migration **file only**. BRN-010 text (`docs/prd/02b-users-roles-branches.md:67`): **"Users assigned one+ branches or company-wide scope flag."** |
| Q-D | **Approved:** `ICurrentBranchScope` = `BranchIds` + `IsCompanyWide` + `CanAccess(Guid)`. |
| Q-E | **Open — do not assume.** Null branch scope must **fail closed for normal requests**; **seed and migration operations must retain the required system-level data access**. No solution chosen. Resolve in Part 2. |

**Removed constraint:** `CK_StorageLocation_IsBlocked_Implies_Inactive` is
**not required by the PRD** and is removed. The only PRD lines are MD-042 "Block
location; no deactivate while holding stock" (`05-02:20`) and §6.2 "Storage …
Yes **if not blocked**" / "Quarantine … **Always blocked**" (`06a:26,29`).
A blocked Storage location can still hold stock and stays active.

## 1. Current disk state (uncommitted partial A1-4 — finish/rewrite)

| Path | Action |
|---|---|
| `.../MasterData.Domain/Warehouse.cs` | Has `Branch` nav + `StorageLocation` collection. |
| `.../MasterData.Domain/StorageLocation.cs` | Renamed from `Location.cs`; class renamed. |
| `.../MasterData.Infrastructure/Location/DefaultLocationDeactivationGuard.cs` | Public placeholder. |
| `.../MasterData.Infrastructure/Data/MasterDataDbContext.cs` | `StorageLocations` DbSet + mappings; **no query filters** (Part 2). |
| `.../Data/Migrations/` | A1-4 migration `20261124181017_A1WarehousesLocations` exists (untracked); snapshot regenerated. |
| `.../PlatformCore.Contracts/Security/ICurrentBranchScope.cs` | Partial single-`BranchId`; **Part 2 only**. |
| `tests/.../WarehouseLocationTests.cs` (unit + integration) | Rewritten for `StorageLocation`, non-filtered code, no blocked⇒inactive. |

`git log`: A1-3 = `708d171`.

## 2. PART 1 — tables only

### 2.1 `master_data.Warehouse` (MD-040, DM-1, DM-3, DM-7)

| Column | Type | Null | Notes |
|---|---|---|---|
| `Id` | `uniqueidentifier` | NOT NULL | PK |
| `BranchId` | `uniqueidentifier` | NOT NULL | FK → `master_data.Branch.Id`, `Restrict` |
| `Code` | `nvarchar(30)` | NOT NULL | **non-filtered** unique company-wide (Q-A) |
| `Name` | `nvarchar(100)` | NOT NULL | |
| `IsActive` | `bit` | NOT NULL | default 1 |
| `CreatedAt` | `datetimeoffset` | NOT NULL | no SQL default; TimeProvider |
| `UpdatedAt` | `datetimeoffset` | NULL | no SQL default |
| `RowVersion` | `rowversion` | NOT NULL | DM-7 |

Indexes: `PK_Warehouse`; `IX_Warehouse_Code` unique (non-filtered); `IX_Warehouse_BranchId`.
FK: `FK_Warehouse_Branch_BranchId` `Restrict`.

### 2.2 `master_data.StorageLocation` (MD-041, MD-042, DM-1 transitive, DM-7)

| Column | Type | Null | Notes |
|---|---|---|---|
| `Id` | `uniqueidentifier` | NOT NULL | PK |
| `WarehouseId` | `uniqueidentifier` | NOT NULL | FK → `Warehouse.Id`, `Restrict` |
| `Type` | `nvarchar(20)` | NOT NULL | CHECK ∈ 5 values; set at creation |
| `Code` | `nvarchar(30)` | NOT NULL | unique per warehouse, filtered `[IsActive]=1` |
| `Name` | `nvarchar(100)` | NOT NULL | |
| `IsBlocked` | `bit` | NOT NULL | default 0 |
| `IsActive` | `bit` | NOT NULL | default 1 |
| `CreatedAt` | `datetimeoffset` | NOT NULL | no SQL default |
| `UpdatedAt` | `datetimeoffset` | NULL | no SQL default |
| `RowVersion` | `rowversion` | NOT NULL | DM-7 |

Indexes: `PK_StorageLocation`; `IX_StorageLocation_WarehouseId_Code` unique filtered `[IsActive]=1`; `IX_StorageLocation_Type`.
Checks: **`CK_StorageLocation_Type_Valid` only**.
FK: `FK_StorageLocation_Warehouse_WarehouseId` `Restrict`.

### 2.3 Five location types (D-16, §6.2)

| Type | On-hand | Available |
|---|---|---|
| `Storage` | yes | **yes, if not blocked** |
| `Staging` | yes | no |
| `Receiving` | yes | no |
| `Quarantine` | yes | no (always blocked) |
| `Returns` | yes | no |

Blocked-in-Storage subtracted once. No `Picking` type.

### 2.4 Tasks

1. Domain: `Warehouse`, `StorageLocation`, `LocationType` (done).
2. Contracts: `ILocationDeactivationGuard` + public placeholder (done).
3. `MasterDataDbContext`: mappings, **no filters** (done).
4. Host DI: port registration (done).
5. Migration **file only** `A1WarehousesLocations` (done; **never** `database update`).
6. Tests rewritten (done).

### 2.5 Tests (NFR-051)

Unit (7): `MD_040_Warehouse_HasBranchId_AndGuidKey`,
`MD_041_StorageLocation_Type_IsOneOfFive_D16`,
`MD_041_StorageLocation_Type_InvalidValue_IsRejectedByDomain`,
`MD_042_StorageLocation_IsBlocked_DefaultsFalse`,
`MD_042_StorageLocation_BlockedButActive_IsLegal_DoesNotImplyInactive`,
`DM_1_WarehouseLocation_TransitiveBranchOwnership`,
`DM_5_DeactivateNotDelete_NoDeleteOperationExists`.

Integration (12, throwaway DBs): `MD_040_Warehouse_PersistsEveryField`,
`MD_040_Warehouse_Code_UniqueCompanyWide_NonFiltered`,
`MD_040_Warehouse_BranchId_FKRestrict_DeactivateNotDelete`,
`MD_041_StorageLocation_AllFiveTypesPersisted`,
`MD_041_StorageLocation_InvalidType_RejectedByCheckConstraint`,
`MD_041_StorageLocation_Code_UniquePerWarehouse_FilteredIndex`,
`MD_042_StorageLocation_BlockedDefaultsFalse_AndBlockedCanStayActive`,
`MD_042_StorageLocation_DeactivateWhileHoldingStock_PortPlaceholderAllows`,
`DM_1_..._Transitive`, `DM_3_..._SurrogateKeysAreGuid`,
`DM_7_RowVersion_IsPresent_AndStaleWriteFails`,
`MIGRATION_A1WarehousesLocations_...` (15 tables; type CHECK; no blocked check).

### 2.6 Docs

- `docs/A1-PROGRESS.md` §1c (done).
- `docs/HANDOFF.md` + `HANDOFF.md` (done, identical).

### 2.7 Validation and stop (Part 1)

`dotnet build` (0/0) → `dotnet test` ×2 green → `dotnet format
--verify-no-changes` → show `git status`, `git diff --stat`, test results.

**Do NOT commit. Do NOT push. Do NOT run `scripts/checkpoint.sh`.** Commit or
push of Part 1 is prohibited unless separately authorized in writing. Wait for
owner review.

## 3. PART 2 — branch scope (later, after review; not now)

1. `ICurrentBranchScope` (Q-D shape) in PlatformCore.Contracts.
2. `platform.User.IsCompanyWide` (Q-C) + PlatformCore migration **file only**.
3. Resolver from `UserBranchScope` + flag; Host scoped registration; **no `AmbientDbSession`**.
4. `MasterDataDbContext.BranchScope` property; filters on `Warehouse` and `StorageLocation` (transitive `Warehouse.BranchId`).
5. Write check `WarehouseWriteGuard.EnsureCanCreate`.
6. DbContext-level tests (A-only, B-only, company-wide, empty, outside-scope rejected).
7. Architecture test: every entity with `BranchId` or a `WarehouseId` parent has a query filter (extend MOD-10).
8. Resolve Q-E: null = fail closed for requests; seed/migration keep system access.
9. **No commit** until reviewed.

## 4. BRN-011…014 in A1-4

No HTTP endpoint (no Master Data permission codes; PLT-022). Data-level only:
- **BRN-011** unknown id → `null`.
- **BRN-012** scope A loading B's warehouse by id → `null`; list returns A only.
- **BRN-013/014** need authorization/HTTP → deferred to the first MasterData endpoint.

## 5. Seed / migration (no user)

Migration is raw SQL (unaffected). Seed/design-time: Q-E open; owner requires
null = fail closed for requests, so seed/migration must keep explicit system
access (decide in Part 2).

## 6. Stop condition

Part 1 only: build, test ×2, format, show git status/diff/test results. **No
commit, no push.** Wait for review. Do not start Part 2 or A1-5.