# Plan: E1 — JWT claim extraction bug in HttpBranchScopeResolver

**Scope:** Fix E1 only. Do not touch E2, E3, E4, Q-C, or documentation. No migrations, no commit/push, no file changes until you approve.

## Diagnosis (confirmed by code inspection — no execution required, all verifiable in repo)

1. `JwtAccessTokenIssuer.Issue` (src/Host/SupplyForge.Host/Auth/JwtAccessTokenIssuer.cs:37) emits exactly one subject claim: `sub` = userId. No `nameid` claim is ever issued.
2. JwtBearer is configured in ServiceCollectionExtensions.cs:196-201 via `JwtAuthDefaults.CreateValidationParameters`, which does **not** set `MapInboundClaims = false`. Default `true` applies, so the JwtBearer handler maps inbound `sub` → `ClaimTypes.NameIdentifier` on the validated `ClaimsPrincipal`. An authenticated request therefore exposes `ClaimTypes.NameIdentifier` = userId and **no raw `sub` claim**.
3. `HttpBranchScopeResolver.ResolveAsync` (src/Host/SupplyForge.Host/Auth/HttpBranchScopeResolver.cs:31-32) reads `user.FindFirst("sub") ?? user.FindFirst("nameid")` — both resolve to `null` on a real mapped JWT → `Guid.TryParse(null)` → false → returns `NoBranchScope.Instance`.
4. `PrincipalSubject.TryGetUserId` (src/Host/SupplyForge.Host/Authorization/PrincipalSubject.cs:21) already implements the correct extraction: `user.FindFirst(ClaimTypes.NameIdentifier) ?? user.FindFirst("sub")`, and its docstring exists precisely to prevent this drift. Same assembly (SupplyForge.Host) → `internal` is accessible from `HttpBranchScopeResolver`.

**Verdict:** E1 is real. Every authenticated HTTP request gets fail-closed `NoBranchScope` — branch-scoped reads return empty, writes rejected. No data leak (fail-closed), but the core Part 2 mechanism is broken for its main consumer. It survived verification because middleware tests use a `StubResolver`, there is no WebApplicationFactory/TestServer, and no branch-scoped HTTP endpoints exist yet.

## Proposed fix (smallest, architecturally correct)

1. **HttpBranchScopeResolver.cs** — replace the manual claim lookup with the established single source of truth:
   ```csharp
   if (!PrincipalSubject.TryGetUserId(user, out var userId))
   {
       return NoBranchScope.Instance;
   }
   return await _provider.ResolveAsync(userId, cancellationToken);
   ```
   Add `using SupplyForge.Host.Authorization;`. Remove the now-unused inline `FindFirst`/`Guid.TryParse`. Zero drift with the create-user path by construction.

2. **Testability (one judgment call)** — `HttpBranchScopeResolver` takes concrete `BranchScopeProvider` (sealed, ctor needs `PlatformCoreDbContext`), so it cannot be unit-tested with a stub today. Extract a small `IBranchScopeProvider` interface from `BranchScopeProvider` (single public method `ResolveAsync(Guid, CancellationToken)`), switch `HttpBranchScopeResolver` ctor to the interface, and register `IBranchScopeProvider → BranchScopeProvider` in DI (ServiceCollectionExtensions.cs:180-183 already registers `IBranchScopeResolver → HttpBranchScopeResolver`). This mirrors the existing `IBranchScopeResolver` / `StubResolver` pattern already used by BranchScopeMiddlewareTests — consistent, not speculative.

   If you prefer to avoid the interface, say so and I'll scope the plan to the inline fix only (test coverage then limited to `PrincipalSubject.TryGetUserId`).

## Affected files

- `src/Host/SupplyForge.Host/Auth/HttpBranchScopeResolver.cs` — the fix.
- `src/Modules/PlatformCore/SupplyForge.PlatformCore.Infrastructure/Services/BranchScopeProvider.cs` — extract `IBranchScopeProvider` (or add separate `IBranchScopeProvider.cs` next to it).
- `src/Host/SupplyForge.Host/ServiceCollectionExtensions.cs` — add `services.AddScoped<IBranchScopeProvider, BranchScopeProvider>();` alongside line 182.
- New test: `tests/PlatformCore.UnitTests/HttpBranchScopeResolverTests.cs` (this project already references SupplyForge.Host and hosts `BranchScopeMiddlewareTests` testing `SupplyForge.Host.Auth` — existing pattern).

## Test strategy

Unit test `HttpBranchScopeResolver.ResolveAsync` with a stub `IBranchScopeProvider`, reproducing actual JWT claim-mapping behavior:

1. Principal with `ClaimTypes.NameIdentifier` = guid (simulates a mapped JWT) → provider `ResolveAsync` invoked with that guid; resolver returns the provider's scope. **(Reproduces the real mapped-JWT path that currently breaks.)**
2. Principal with only a raw `sub` claim (MapInboundClaims-off scenario) → fallback `"sub"` works.
3. Unauthenticated principal (`Identity.IsAuthenticated != true`) → `NoBranchScope`, provider **not** called.
4. Unparseable subject value → `NoBranchScope`, provider not called.

No WebApplicationFactory needed (none exists in repo). Verify the stub records the exact `userId` passed, asserting claim-extraction correctness independent of EF.

## Constraints respected

- No edits/create/delete/format of source files yet; plan only.
- E2, E3, E4, Q-C, documentation left untouched.
- No migrations, no commit/push, no reset/stash/checkout.
- All existing uncommitted changes preserved.
- Follows SupplyForge layered architecture (Host → module contracts/infrastructure; no business logic in API layer; DTOs/contracts only).

## Open decision (your reply)

Confirm the plan, and specifically whether to include the `IBranchScopeProvider` interface extraction (recommended, enables the stub test) or limit to the inline `PrincipalSubject.TryGetUserId` fix only.
