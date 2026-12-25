using System.Data;
using Microsoft.Data.SqlClient;

namespace SupplyForge.DemoDataGenerator;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var masterConnectionString = args.Length > 0 ? args[0] : null;
        var targetConnectionString = args.Length > 1 ? args[1] : null;

        if (string.IsNullOrWhiteSpace(masterConnectionString) || string.IsNullOrWhiteSpace(targetConnectionString))
        {
            Console.Error.WriteLine("Usage: SupplyForge.DemoDataGenerator <master-connection-string> <target-connection-string>");
            Console.Error.WriteLine("  The target database name must be a validated 'b4_demo_' name: " +
            "the prefix followed by 1-120 letters, digits or underscores.");
            return 1;
        }

        try
        {
            await DemoSeeder.SeedAsync(masterConnectionString, targetConnectionString);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[DemoSeeder] FAILED: {ex}");
            return 1;
        }
    }
}
