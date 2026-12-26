using System.IO;

namespace SupplyForge.ArchitectureTests;

/// <summary>
/// NFR-070 (P1A): Timestamps UTC; display company timezone.
/// Convention test that guards against local-time APIs
/// (<see cref="DateTime.Now"/> / <see cref="DateTimeOffset.Now"/>) being
/// introduced into production source. Scans all <c>src/**/*.cs</c> files
/// rather than compiled assemblies, since method-body IL inspection would
/// require an additional dependency.
/// </summary>
public class NFR_070_TimestampsUtcConventionTests
{
    [Fact]
    public void NFR_070_NoLocalTimeApis_InProductionSource()
    {
        var srcDir = ResolveSrcDirectory();
        var files = Directory.GetFiles(srcDir, "*.cs", SearchOption.AllDirectories);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(srcDir, file);
            if (rel.StartsWith("obj" + Path.DirectorySeparatorChar) ||
                rel.StartsWith("bin" + Path.DirectorySeparatorChar))
            {
                continue;
            }

            var lineNumber = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNumber++;
                var trimmed = line.Trim();
                // Skip comments and the UtcNow variants we want to allow.
                if (trimmed.StartsWith("//") || trimmed.StartsWith("/*") || trimmed.StartsWith("*"))
                {
                    continue;
                }
                if (trimmed.Contains("DateTime.Now") ||
                    trimmed.Contains("DateTimeOffset.Now"))
                {
                    violations.Add($"{rel}({lineNumber}): {trimmed}");
                }
            }
        }

        Assert.Empty(violations);
    }

    private static string ResolveSrcDirectory()
    {
        // Walk up from the test assembly's output directory until we find
        // the solution root (marker: SupplyForge.slnx), then return src/.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SupplyForge.slnx")))
        {
            dir = dir.Parent;
        }
        if (dir is null)
        {
            throw new DirectoryNotFoundException("SupplyForge.slnx not found walking up from test output directory.");
        }
        return Path.Combine(dir.FullName, "src");
    }
}
