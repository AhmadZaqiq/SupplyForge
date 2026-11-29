using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SupplyForge.Integrations.Domain;
using SupplyForge.Integrations.Infrastructure.Data;

namespace SupplyForge.Integrations.Infrastructure.Outbox;

/// <summary>
/// OUT-02 / OUT-03 / OUT-06 / OUT-07 / MOD-TXN-02 / MOD-TXN-03: reliable
/// at-least-once outbox dispatcher.
///
/// <para>Safe concurrent claiming: each sweep atomically moves a batch of due
/// <c>Pending</c> rows to <c>Processing</c> with a single
/// <c>UPDATE … OUTPUT</c> guarded by <c>WITH (UPDLOCK, READPAST)</c>, so two
/// workers can never claim the same row. A claimed row carries a lease
/// (<see cref="OutboxMessage.ClaimedAt"/>); a worker that crashes before it
/// records the outcome leaves the row <c>Processing</c>, and the next sweep
/// reclaims it after <see cref="OutboxOptions.InFlightLease"/> — at-least-once
/// across crashes (OUT-02), never exactly-once.</para>
///
/// <para>Delivery runs <b>outside</b> any database transaction (MOD-TXN-02):
/// consumers are invoked after the claim commits and before the outcome is
/// recorded, so an external call never holds a DB transaction open. The
/// producing transaction already committed before the row became claimable
/// (MOD-TXN-03) — the publisher wrote the row in its own transaction
/// (OUT-01).</para>
///
/// <para>Consumers are idempotent (OUT-02): the dispatcher dedupes by message
/// id through <c>InboxMessage</c>, but a crash between a successful consumer
/// call and the processed-mark can still re-deliver, so consumers must tolerate
/// a duplicate <see cref="OutboxEventEnvelope.EventId"/>.</para>
/// </summary>
public sealed class OutboxDispatcher
{
    private readonly IntegrationsDbContext _db;
    private readonly IReadOnlyList<IOutboxConsumer> _consumers;
    private readonly TimeProvider _clock;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxDispatcher> _logger;

    public OutboxDispatcher(
        IntegrationsDbContext db,
        IEnumerable<IOutboxConsumer> consumers,
        TimeProvider clock,
        OutboxOptions options,
        ILogger<OutboxDispatcher> logger)
    {
        _db = db;
        _consumers = consumers.ToList();
        _clock = clock;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Runs one dispatch sweep: reclaim crashed claims, claim a due batch, then
    /// deliver each claimed row. Returns the number of rows delivered
    /// successfully this sweep. A per-row failure is logged and the row is left
    /// <c>Processing</c> so the next sweep reclaims it (never silently dropped).
    /// </summary>
    public async Task<int> DispatchOnceAsync(CancellationToken cancellationToken = default)
    {
        var connection = _db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        var now = _clock.GetUtcNow();
        await ReclaimCrashedClaimsAsync(connection, now - _options.InFlightLease, cancellationToken);

        var batch = await ClaimBatchAsync(connection, _options.BatchSize, now, cancellationToken);
        var delivered = 0;
        foreach (var row in batch)
        {
            try
            {
                delivered += await DeliverOneAsync(connection, row, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // Host shutdown — the row stays Processing and is reclaimed.
            }
            catch (Exception ex)
            {
                // A storage error on one row must not stall the batch; the row
                // stays Processing and the lease reclaim re-schedules it.
                _logger.LogError(ex, "Outbox delivery failed for {MessageId}.", row.Id);
            }
        }

        return delivered;
    }

    /// <summary>
    /// OUT-03: visible manual retry. Moves a dead-lettered row back to
    /// <c>Pending</c> with a fresh attempt budget, preserving message identity
    /// (<see cref="OutboxMessage.Id"/>), original <c>OccurredAt</c>, and the
    /// last error. Returns <c>true</c> when a dead-lettered row was requeued.
    /// </summary>
    public async Task<bool> RetryDeadLetterAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        var connection = _db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE integrations.OutboxMessage " +
            "SET Status = 'Pending', NextAttemptAt = NULL, AttemptCount = 0, ClaimedAt = NULL, ClaimId = NULL " +
            "WHERE Id = @id AND Status = 'DeadLetter';";
        AddParameter(command, "@id", messageId);

        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        return affected > 0;
    }

    private async Task<int> DeliverOneAsync(DbConnection connection, ClaimedOutboxRow row, CancellationToken ct)
    {
        var inboxStatus = await GetInboxStatusAsync(connection, row.Id, ct);

        // OUT-02: already delivered (inbox Processed) ⇒ mark the outbox row
        // processed and skip consumers (duplicate delivery is a no-op). The
        // claim-fenced mark is a no-op if this worker already lost ownership.
        if (inboxStatus == "Processed")
        {
            await MarkProcessedAsync(connection, row.Id, row.ClaimId, _clock.GetUtcNow(), ct);
            return 0;
        }

        // Ensure the dedupe ledger row exists before delivery.
        if (inboxStatus is null)
        {
            await InsertInboxAsync(connection, row.Id, row.EventType, row.PayloadJson, _clock.GetUtcNow(), ct);
        }

        // Consumer invocation — OUTSIDE any DB transaction (MOD-TXN-02).
        var envelope = new OutboxEventEnvelope(
            row.Id, row.EventType, row.Version, row.OccurredAt,
            row.CorrelationId, row.CausationId, row.BranchId, row.PayloadJson);

        string? failure = null;
        foreach (var consumer in _consumers)
        {
            if (!string.Equals(consumer.EventType, row.EventType, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                await consumer.HandleAsync(envelope, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                break;
            }
        }

        var now = _clock.GetUtcNow();
        if (failure is null)
        {
            // Batch D.1: the claim-fenced mark only commits if this worker
            // still owns the claim. A stale worker (lease expired, reclaimed by
            // a newer worker) gets false here and must not touch Inbox/Outbox.
            var completed = await MarkProcessedAsync(connection, row.Id, row.ClaimId, now, ct);
            if (!completed)
            {
                _logger.LogWarning(
                    "Outbox {MessageId} claim was lost before the processed mark; a newer worker owns it.",
                    row.Id);
                return 0;
            }

            return 1;
        }

        var failed = await MarkFailedAsync(connection, row.Id, row.ClaimId, row.AttemptCount, failure, now, ct);
        if (!failed)
        {
            _logger.LogWarning(
                "Outbox {MessageId} claim was lost before the failure mark; a newer worker owns it.",
                row.Id);
        }

        return 0;
    }

    /// <summary>
    /// Batch D.1: claim-fenced success record. The Outbox update is guarded on
    /// <c>Status = 'Processing' AND ClaimId = @claimId</c>; if zero rows are
    /// affected this worker lost ownership (a newer worker reclaimed and
    /// re-claimed the row), so the transaction rolls back and Inbox is left
    /// untouched. Returns <c>true</c> only when this worker committed the
    /// outcome.
    /// </summary>
    private async Task<bool> MarkProcessedAsync(
        DbConnection connection, Guid id, Guid claimId, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var outbox = connection.CreateCommand())
        {
            outbox.Transaction = tx;
            outbox.CommandText =
                "UPDATE integrations.OutboxMessage " +
                "SET Status = 'Processed', ProcessedAt = @now, ClaimedAt = NULL, ClaimId = NULL, NextAttemptAt = NULL " +
                "WHERE Id = @id AND Status = 'Processing' AND ClaimId = @claimId;";
            AddParameter(outbox, "@id", id);
            AddParameter(outbox, "@claimId", claimId);
            AddParameter(outbox, "@now", now);
            if (await outbox.ExecuteNonQueryAsync(ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
        }

        await using (var inbox = connection.CreateCommand())
        {
            inbox.Transaction = tx;
            inbox.CommandText =
                "UPDATE integrations.InboxMessage SET Status = 'Processed', ProcessedAt = @now, LastError = NULL WHERE Id = @id;";
            AddParameter(inbox, "@id", id);
            AddParameter(inbox, "@now", now);
            await inbox.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Batch D.1: claim-fenced failure record. Same guard as
    /// <see cref="MarkProcessedAsync"/> — a stale worker that lost the claim
    /// rolls back and leaves the current owner's Outbox/Inbox state intact.
    /// Returns <c>true</c> only when this worker committed the outcome.
    /// </summary>
    private async Task<bool> MarkFailedAsync(
        DbConnection connection, Guid id, Guid claimId, int attemptsSoFar, string error, DateTimeOffset now, CancellationToken ct)
    {
        // attemptsSoFar is the post-claim count (the claim incremented it).
        var deadLetter = attemptsSoFar >= _options.MaxAttempts;
        var status = deadLetter ? "DeadLetter" : "Pending";
        DateTimeOffset? nextAttemptAt = deadLetter
            ? null
            : now + OutboxOptions.ComputeBackoff(attemptsSoFar, _options.RetryBaseDelay, _options.RetryMaxDelay);

        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var outbox = connection.CreateCommand())
        {
            outbox.Transaction = tx;
            outbox.CommandText =
                "UPDATE integrations.OutboxMessage " +
                "SET Status = @status, NextAttemptAt = @next, LastError = @err, ClaimedAt = NULL, ClaimId = NULL " +
                "WHERE Id = @id AND Status = 'Processing' AND ClaimId = @claimId;";
            AddParameter(outbox, "@id", id);
            AddParameter(outbox, "@claimId", claimId);
            AddParameter(outbox, "@status", status);
            AddParameter(outbox, "@next", (object?)nextAttemptAt ?? DBNull.Value);
            AddParameter(outbox, "@err", error);
            if (await outbox.ExecuteNonQueryAsync(ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return false;
            }
        }

        await using (var inbox = connection.CreateCommand())
        {
            inbox.Transaction = tx;
            inbox.CommandText =
                "UPDATE integrations.InboxMessage SET Status = 'Failed', LastError = @err WHERE Id = @id;";
            AddParameter(inbox, "@id", id);
            AddParameter(inbox, "@err", error);
            await inbox.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task ReclaimCrashedClaimsAsync(
        DbConnection connection, DateTimeOffset leaseCutoff, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        // Batch D.1: reclaim invalidates the stale fencing token (ClaimId →
        // NULL) so the worker that lost the lease can never record an outcome.
        // The next claim mints a fresh token.
        command.CommandText =
            "UPDATE integrations.OutboxMessage SET Status = 'Pending', ClaimedAt = NULL, ClaimId = NULL " +
            "WHERE Status = 'Processing' AND ClaimedAt < @cutoff;";
        AddParameter(command, "@cutoff", leaseCutoff);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<ClaimedOutboxRow>> ClaimBatchAsync(
        DbConnection connection, int batchSize, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "WITH due AS (" +
            "  SELECT TOP (@batch) Id FROM integrations.OutboxMessage WITH (UPDLOCK, READPAST) " +
            "  WHERE Status = 'Pending' AND (NextAttemptAt IS NULL OR NextAttemptAt <= @now) " +
            "  ORDER BY OccurredAt" +
            ") " +
            "UPDATE o SET Status = 'Processing', ClaimedAt = @now, ClaimId = NEWID(), AttemptCount = o.AttemptCount + 1 " +
            "OUTPUT inserted.Id, inserted.EventType, inserted.Version, inserted.PayloadJson, " +
            "       inserted.CorrelationId, inserted.CausationId, inserted.BranchId, " +
            "       inserted.OccurredAt, inserted.AttemptCount, inserted.ClaimId " +
            "FROM integrations.OutboxMessage o INNER JOIN due ON due.Id = o.Id;";
        AddParameter(command, "@batch", batchSize);
        AddParameter(command, "@now", now);

        var rows = new List<ClaimedOutboxRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new ClaimedOutboxRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                (DateTimeOffset)reader.GetValue(7),
                reader.GetInt32(8),
                reader.GetGuid(9)));
        }

        return rows;
    }

    private static async Task<string?> GetInboxStatusAsync(DbConnection connection, Guid id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM integrations.InboxMessage WHERE Id = @id;";
        AddParameter(command, "@id", id);
        var result = await command.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : (string)result;
    }

    private static async Task InsertInboxAsync(
        DbConnection connection, Guid id, string eventType, string payload, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO integrations.InboxMessage (Id, MessageKey, EventType, PayloadJson, Status, ReceivedAt) " +
            "VALUES (@id, @key, @type, @payload, 'Received', @now);";
        AddParameter(command, "@id", id);
        AddParameter(command, "@key", id.ToString());
        AddParameter(command, "@type", eventType);
        AddParameter(command, "@payload", payload);
        AddParameter(command, "@now", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private sealed record ClaimedOutboxRow(
        Guid Id,
        string EventType,
        int Version,
        string PayloadJson,
        string? CorrelationId,
        Guid? CausationId,
        string? BranchId,
        DateTimeOffset OccurredAt,
        int AttemptCount,
        Guid ClaimId);
}