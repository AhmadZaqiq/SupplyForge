namespace SupplyForge.PlatformCore.Contracts.Security;

/// <summary>
/// Thrown when an optimistic-concurrency conflict is detected on <see cref="DbUpdateConcurrencyException"/>
/// during <c>SaveChangesAsync</c>. Distinct from unrelated domain errors so callers can
/// distinguish concurrency rejections from business-rule violations. Mapped to HTTP 409.
/// </summary>
public class ConcurrencyConflictException : InvalidOperationException
{
    public ConcurrencyConflictException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
