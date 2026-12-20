namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// TEST-HYGIENE-1 (NFR-050): after the fixture disposes, its throwaway
/// database no longer exists on the server (sys.databases check via
/// <see cref="ThrowawayDatabase.DatabaseExistsAsync"/>). Guards the
/// DropAsync cleanup path against silent leaks.
/// </summary>
public class ThrowawayDatabaseCleanupTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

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
        _dbName = ThrowawayDatabase.NewName("CleanupProbe");
        await ThrowawayDatabase.CreateAsync(_dbName);
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    [Fact]
    public async Task NFR_050_Dispose_RemovesThrowawayDatabase()
    {
        Assert.True(await ThrowawayDatabase.DatabaseExistsAsync(_dbName));

        await DisposeAsync();

        Assert.False(await ThrowawayDatabase.DatabaseExistsAsync(_dbName));
    }
}
