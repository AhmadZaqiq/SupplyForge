namespace SupplyForge.Fulfillment.Contracts;

/// <summary>
/// Read-only query contract for dispatch notes (FUL-034).
/// Branch isolation is fail-closed (BRN-011…014): out-of-scope dispatches
/// are invisible (null), never an access error.
/// </summary>
public interface IDispatchQuery
{
    /// <summary>
    /// Returns the dispatch note data for the given dispatch ID, or null if
    /// the dispatch does not exist or is outside the caller's branch scope.
    /// </summary>
    Task<DispatchNoteDto?> GetDispatchAsync(
        Guid dispatchId,
        CancellationToken cancellationToken = default);
}
