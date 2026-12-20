using System.Text.Json;
using SupplyForge.Shared.Auditing;

namespace SupplyForge.PlatformCore.UnitTests;

/// <summary>
/// PLT-043 (AUDIT-READ-1 inc. 2): changed-field maps carry only changed
/// fields as {old, new}; creates carry the new values; status changes
/// carry old/new + reason. PLT-044 redaction is applied to the output.
/// </summary>
public sealed class AuditChangeMapTests
{
    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public void PLT_043_ChangedFields_OnlyChangedFieldsIncludedWithOldAndNew()
    {
        var before = new Dictionary<string, object?>
        {
            ["name"] = "before-name",
            ["qty"] = 10m,
            ["note"] = "unchanged",
        };
        var after = new Dictionary<string, object?>
        {
            ["name"] = "after-name",
            ["qty"] = 10m,
            ["note"] = "unchanged",
        };

        var root = Parse(AuditChangeMap.BuildChangedFields(before, after));

        Assert.True(root.TryGetProperty("name", out var name));
        Assert.Equal("before-name", name.GetProperty("old").GetString());
        Assert.Equal("after-name", name.GetProperty("new").GetString());
        Assert.False(root.TryGetProperty("qty", out _));
        Assert.False(root.TryGetProperty("note", out _));
    }

    [Fact]
    public void PLT_043_ChangedFields_AddedAndRemovedFieldsCaptured()
    {
        var before = new Dictionary<string, object?> { ["removed"] = "gone" };
        var after = new Dictionary<string, object?> { ["added"] = 42 };

        var root = Parse(AuditChangeMap.BuildChangedFields(before, after));

        Assert.Equal(JsonValueKind.Null, root.GetProperty("added").GetProperty("old").ValueKind);
        Assert.Equal(42, root.GetProperty("added").GetProperty("new").GetInt32());
        Assert.Equal("gone", root.GetProperty("removed").GetProperty("old").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("removed").GetProperty("new").ValueKind);
    }

    [Fact]
    public void PLT_043_CreatedValues_IncludesAllNewValues()
    {
        var values = new Dictionary<string, object?>
        {
            ["name"] = "created-thing",
            ["qty"] = 3,
        };

        var root = Parse(AuditChangeMap.BuildCreatedValues(values));

        Assert.Equal("created-thing", root.GetProperty("name").GetString());
        Assert.Equal(3, root.GetProperty("qty").GetInt32());
    }

    [Fact]
    public void PLT_043_StatusChange_IncludesOldNewAndReason()
    {
        var root = Parse(AuditChangeMap.BuildStatusChange("Draft", "Confirmed", "approved by manager"));

        Assert.Equal("Draft", root.GetProperty("status").GetProperty("old").GetString());
        Assert.Equal("Confirmed", root.GetProperty("status").GetProperty("new").GetString());
        Assert.Equal("approved by manager", root.GetProperty("reason").GetString());
    }

    [Fact]
    public void PLT_043_StatusChange_NullReasonIsOmitted()
    {
        var root = Parse(AuditChangeMap.BuildStatusChange("Draft", "Confirmed", null));

        Assert.False(root.TryGetProperty("reason", out _));
    }

    [Fact]
    public void PLT_044_ChangedFields_RedactsSensitiveValues()
    {
        var before = new Dictionary<string, object?>
        {
            ["password"] = "old-password",
            ["cardNumber"] = "4111111111111111",
        };
        var after = new Dictionary<string, object?>
        {
            ["password"] = "new-password-123",
            ["cardNumber"] = "5500005555555559",
        };

        var json = AuditChangeMap.BuildChangedFields(before, after);

        Assert.DoesNotContain("new-password-123", json);
        Assert.DoesNotContain("5500005555555559", json);
        Assert.Contains(SensitiveDataRedactor.RedactedValue, json);
        // PLT-044: payment instrument numbers keep only the last 4.
        Assert.Contains("5559", json);
    }
}
