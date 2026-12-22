using Xunit;

namespace SupplyForge.Reporting.UnitTests;

public class ReportingModuleMarkerTests
{
    [Fact]
    public void ModuleMarker_IsPublicType()
    {
        var type = typeof(SupplyForge.Reporting.ModuleContractsMarker);
        Assert.True(type.IsPublic);
        Assert.True(type.IsSealed);
        Assert.True(type.IsAbstract);
    }
}
