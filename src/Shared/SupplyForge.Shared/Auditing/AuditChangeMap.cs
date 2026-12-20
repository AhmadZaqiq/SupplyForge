using System.Text.Json;
using System.Text.Json.Nodes;

namespace SupplyForge.Shared.Auditing;

/// <summary>
/// PLT-043: builds the audit <c>detailsJson</c> payloads the PRD requires —
/// for updates a changed-field map (<c>field → {old, new}</c>, unchanged
/// fields omitted), for creates the new values, and for status changes the
/// status old/new plus reason. Output is PLT-044-redacted before returning
/// (the audit writer redacts again at persistence, so this is
/// defense-in-depth, not the only line of defense).
/// </summary>
public static class AuditChangeMap
{
    private static readonly JsonSerializerOptions ValueOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>
    /// Changed-field map for an update: every field whose value differs
    /// between <paramref name="before"/> and <paramref name="after"/>
    /// (including fields added in <paramref name="after"/> and fields
    /// removed from it, the latter with a null new value). Unchanged
    /// fields are omitted.
    /// </summary>
    public static string BuildChangedFields(
        IReadOnlyDictionary<string, object?> before,
        IReadOnlyDictionary<string, object?> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var changes = new JsonObject();

        foreach (var (field, newValue) in after)
        {
            before.TryGetValue(field, out var oldValue);
            if (!ValuesEqual(oldValue, newValue))
            {
                changes[field] = ChangeEntry(field, oldValue, newValue);
            }
        }

        foreach (var (field, oldValue) in before)
        {
            if (!after.ContainsKey(field))
            {
                changes[field] = ChangeEntry(field, oldValue, null);
            }
        }

        return changes.ToJsonString();
    }

    /// <summary>All new values for a create (PLT-043).</summary>
    public static string BuildCreatedValues(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var created = new JsonObject();
        foreach (var (field, value) in values)
        {
            created[field] = ToNode(value);
        }

        return Redact(created.ToJsonString());
    }

    /// <summary>
    /// Status-change payload: <c>{"status":{"old":…,"new":…}}</c> plus the
    /// reason when one was supplied (PLT-043).
    /// </summary>
    public static string BuildStatusChange(string? oldStatus, string? newStatus, string? reason)
    {
        var payload = new JsonObject
        {
            ["status"] = ChangeEntry("status", oldStatus, newStatus),
        };

        if (!string.IsNullOrWhiteSpace(reason))
        {
            payload["reason"] = reason;
        }

        return Redact(payload.ToJsonString());
    }

    private static JsonObject ChangeEntry(string field, object? oldValue, object? newValue) => new()
    {
        ["old"] = RedactedLeaf(field, oldValue),
        ["new"] = RedactedLeaf(field, newValue),
    };

    /// <summary>
    /// PLT-044 per leaf: redacts one value under its field name so the
    /// payment-instrument keep-last-4 rule applies to the value itself.
    /// (Redacting the finished {old,new} object instead would replace the
    /// whole entry under the parent field name and lose that semantics.)
    /// </summary>
    private static JsonNode? RedactedLeaf(string field, object? value)
    {
        var probe = new JsonObject { [field] = ToNode(value) };
        var redacted = JsonNode.Parse(Redact(probe.ToJsonString())) as JsonObject;
        return redacted?[field]?.DeepClone();
    }

    private static JsonNode? ToNode(object? value) =>
        value is null ? null : JsonSerializer.SerializeToNode(value, ValueOptions);

    private static bool ValuesEqual(object? oldValue, object? newValue) =>
        string.Equals(
            ToNode(oldValue)?.ToJsonString(),
            ToNode(newValue)?.ToJsonString(),
            StringComparison.Ordinal);

    private static string Redact(string json) =>
        SensitiveDataRedactor.RedactDetails(json) ?? json;
}
