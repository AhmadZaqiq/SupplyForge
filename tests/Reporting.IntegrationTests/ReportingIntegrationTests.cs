using Xunit;

namespace SupplyForge.Reporting.IntegrationTests;

public class ReportingDbContextSmokeTests
{
    [Fact]
    public void ReportingModule_ContractsMarker_IsPublic()
    {
        var type = typeof(SupplyForge.Reporting.ModuleContractsMarker);
        Assert.True(type.IsPublic);
    }
}
