using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace SupplyForge.Sales.Infrastructure.Data;

/// <summary>
/// Design-time factory for EF migrations (dotnet ef migrations add). It never
/// opens a connection — <c>migrations add</c> only snapshots the model — and
/// <c>database update</c> is an owner-approved action run against ephemeral or
/// throwaway databases only.
/// <para>
/// Uses the fail-closed default scope (<see cref="BranchScopeDefaults.NoScope"/>);
/// the model snapshot does not depend on branch access. The explicit system
/// scope (Q-E option a) is set by the Host at runtime, never here.
/// </para>
/// </summary>
public sealed class SalesDbContextFactory : IDesignTimeDbContextFactory<SalesDbContext>
{
    public SalesDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlServer(
                "Server=localhost,1433;Database=SupplyForge;User Id=sa;Password=SupplyForge_Dev_2026!;TrustServerCertificate=True",
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", SalesDbContext.Schema))
            .Options, BranchScopeDefaults.NoScope);
}