using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace SealedFga.Fga.Outbox;

/// <summary>
///     A point-in-time snapshot of the outbox's backlog, for programmatic in-process monitoring:
///     SealedFGA ships no HTTP endpoints — consumers decide what, if anything, to expose
///     (e.g. via their own health-check or metrics infrastructure).
/// </summary>
public sealed record SealedFgaOutboxStats {
    /// <summary>Unprocessed rows that will still be retried (eligible or backed off).</summary>
    public required int PendingCount { get; init; }

    /// <summary>
    ///     Unprocessed rows whose attempts are exhausted — permanently failed and no longer
    ///     retried. A non-zero value means the database and OpenFGA may have silently diverged;
    ///     this is the outbox's primary alert condition.
    /// </summary>
    public required int ParkedCount { get; init; }

    /// <summary>
    ///     Age of the oldest still-pending row (by enqueue time), or <c>null</c> when nothing is
    ///     pending. A growing value means the backlog is not draining (e.g. OpenFGA outage, or
    ///     rows blocked behind a parked fence) and propagation SLOs are at risk.
    /// </summary>
    public required TimeSpan? OldestPendingAge { get; init; }
}

/// <summary>Query helper computing <see cref="SealedFgaOutboxStats" /> from the outbox table.</summary>
public static class SealedFgaOutboxStatsExtensions {
    /// <summary>
    ///     Computes the current outbox backlog stats. Plain LINQ over the outbox table — works on
    ///     any provider, including InMemory.
    /// </summary>
    /// <param name="context">The DbContext hosting the outbox table.</param>
    /// <param name="maxAttempts">
    ///     The parked threshold — pass the configured <see cref="SealedFgaOptions.OutboxMaxAttempts" />.
    /// </param>
    /// <param name="timeProvider">Clock for the age computation; defaults to the system clock.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<SealedFgaOutboxStats> GetSealedFgaOutboxStatsAsync(
        this DbContext context,
        int maxAttempts,
        TimeProvider? timeProvider = null,
        CancellationToken ct = default
    ) {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var set = context.Set<SealedFgaOutboxEntry>().AsNoTracking();

        var pendingCount = await set.CountAsync(
            e => e.ProcessedAtUtc == null && e.Attempts < maxAttempts,
            ct
        );
        var parkedCount = await set.CountAsync(
            e => e.ProcessedAtUtc == null && e.Attempts >= maxAttempts,
            ct
        );
        var oldestPendingCreatedAt = pendingCount == 0
            ? null
            : await set.Where(e => e.ProcessedAtUtc == null && e.Attempts < maxAttempts)
                       .MinAsync(e => (DateTime?) e.CreatedAtUtc, ct);

        return new SealedFgaOutboxStats {
            PendingCount = pendingCount,
            ParkedCount = parkedCount,
            OldestPendingAge = oldestPendingCreatedAt == null ? null : now - oldestPendingCreatedAt,
        };
    }

    /// <summary>
    ///     Makes every parked row eligible again by resetting its attempt count, for use once the
    ///     cause of the rejections is fixed (e.g. the matching authorization model has been pushed).
    ///     A parked row is a relation change that never reached OpenFGA — for a delete, access that
    ///     is still granted — so parked rows should be requeued or resolved, never left.
    /// </summary>
    /// <param name="context">The DbContext hosting the outbox table.</param>
    /// <param name="maxAttempts">
    ///     The parked threshold — pass the configured <see cref="SealedFgaOptions.OutboxMaxAttempts" />.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of rows requeued.</returns>
    public static Task<int> RequeueParkedSealedFgaOutboxRowsAsync(
        this DbContext context,
        int maxAttempts,
        CancellationToken ct = default
    ) => RequeueParkedSealedFgaOutboxRowsAsync(context, maxAttempts, clearAuthorizationModelId: false, ct);

    /// <summary>
    ///     <inheritdoc cref="RequeueParkedSealedFgaOutboxRowsAsync(DbContext,int,CancellationToken)" />
    ///     With <paramref name="clearAuthorizationModelId" />, the rows also drop their stored
    ///     <see cref="SealedFgaOutboxEntry.AuthorizationModelId" /> and are retried against the drainer's
    ///     own model — for rows parked because the model they were stamped with is not in the store.
    /// </summary>
    /// <param name="context">The DbContext hosting the outbox table.</param>
    /// <param name="maxAttempts">
    ///     The parked threshold — pass the configured <see cref="SealedFgaOptions.OutboxMaxAttempts" />.
    /// </param>
    /// <param name="clearAuthorizationModelId">Whether to also clear the rows' stored model id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of rows requeued.</returns>
    public static async Task<int> RequeueParkedSealedFgaOutboxRowsAsync(
        this DbContext context,
        int maxAttempts,
        bool clearAuthorizationModelId,
        CancellationToken ct = default
    ) {
        var parked = context.Set<SealedFgaOutboxEntry>()
                            .Where(e => e.ProcessedAtUtc == null && e.Attempts >= maxAttempts);

        // Relational: a set-based update that leaves the caller's own pending changes unsaved.
        if (context.Database.IsRelational()) {
            return clearAuthorizationModelId
                ? await parked.ExecuteUpdateAsync(
                    s => s.SetProperty(e => e.Attempts, 0)
                          .SetProperty(e => e.NextAttemptUtc, (DateTime?) null)
                          .SetProperty(e => e.AuthorizationModelId, (string?) null),
                    ct
                )
                : await parked.ExecuteUpdateAsync(
                    s => s.SetProperty(e => e.Attempts, 0).SetProperty(e => e.NextAttemptUtc, (DateTime?) null),
                    ct
                );
        }

        var rows = await parked.ToListAsync(ct);
        foreach (var row in rows) {
            row.Attempts = 0;
            row.NextAttemptUtc = null;
            if (clearAuthorizationModelId) {
                row.AuthorizationModelId = null;
            }
        }

        await context.SaveChangesAsync(ct);
        return rows.Count;
    }
}
