using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SealedFga.Fga.Outbox;

/// <summary>
///     Background worker that drains the SealedFGA outbox into OpenFGA, woken by
///     <see cref="SealedFgaOutboxSignal" /> as soon as an enqueuing transaction commits and falling
///     back to polling every <see cref="SealedFgaOptions.OutboxPollInterval" />. Registered
///     automatically by the generated <c>ConfigureSealedFga&lt;TDbContext&gt;()</c>.
///     Cluster-safe: on relational providers only the replica holding the drainer lease
///     (<see cref="SealedFgaOutboxLease" />) drains — the lease is renewed ahead of every drain
///     pass and kept alive while the pass runs, and other replicas take over once it lapses.
///     Non-relational providers (InMemory) are single-process by definition and always drain. The
///     leader also runs the periodic retention sweep
///     (<see cref="SealedFgaOptions.OutboxRetentionPeriod" />).
/// </summary>
/// <typeparam name="TDbContext">The consumer's <see cref="DbContext" /> that hosts the outbox table.</typeparam>
public class SealedFgaOutboxHostedService<TDbContext>(
    IServiceProvider serviceProvider,
    IOptions<SealedFgaOptions> options,
    SealedFgaOutboxSignal signal,
    ILogger<SealedFgaOutboxHostedService<TDbContext>>? logger = null
) : BackgroundService
    where TDbContext : DbContext {
    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    /// <summary>This replica's lease identity for the lifetime of the hosted service.</summary>
    private readonly string _holderId = Guid.NewGuid().ToString("N");

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        var opts = options.Value;

        // Allows consumers to opt out of the built-in drainer (e.g. to drain manually / in tests).
        if (!opts.RunOutboxDrainer) {
            return;
        }

        var timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var nextSweepUtc = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested) {
            try {
                using var scope = serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<TDbContext>();
                var fgaService = scope.ServiceProvider.GetRequiredService<SealedFgaService>();

                var isLeader = await TryAcquireOrRenewLeaseAsync(context, opts, timeProvider, stoppingToken);
                if (isLeader) {
                    // Drain until the queue is empty (or nothing is currently eligible), renewing
                    // the lease ahead of every pass so a lost lease stops the drain within one pass.
                    int changed;
                    do {
                        changed = await DrainOnceUnderLeaseAsync(
                            context,
                            fgaService,
                            opts,
                            timeProvider,
                            stoppingToken
                        );
                    } while (changed > 0
                             && !stoppingToken.IsCancellationRequested
                             && await TryAcquireOrRenewLeaseAsync(context, opts, timeProvider, stoppingToken));

                    var now = timeProvider.GetUtcNow().UtcDateTime;
                    if (now >= nextSweepUtc
                        && !stoppingToken.IsCancellationRequested
                        && await TryAcquireOrRenewLeaseAsync(context, opts, timeProvider, stoppingToken)) {
                        await SealedFgaOutboxRetentionSweeper.SweepAsync(
                            context,
                            opts.OutboxRetentionPeriod,
                            opts.OutboxMaxAttempts,
                            timeProvider,
                            stoppingToken
                        );
                        nextSweepUtc = now.Add(SweepInterval);
                    }
                }
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                // Graceful shutdown.
                break;
            } catch (Exception ex) {
                // Never let the loop die on an unexpected error; per-row failures are already handled
                // inside the drainer. Wait for the next poll and try again.
                logger?.LogWarning(
                    ex,
                    "SealedFGA outbox drain pass failed; queued relation changes stay pending until a "
                    + "later pass succeeds."
                );
            }

            // Taken after the pass, so an enqueue that committed while it ran leaves this already
            // completed and the next pass starts immediately instead of sleeping through the change.
            var wakeUp = signal.WaitAsync();
            try {
                var poll = Task.Delay(opts.OutboxPollInterval, timeProvider, stoppingToken);
                if (await Task.WhenAny(poll, wakeUp) == poll) {
                    // Observes cancellation; a poll left pending because the signal won is merely
                    // cancelled on shutdown, which needs no observation.
                    await poll;
                }
            } catch (OperationCanceledException) {
                break;
            }
        }
    }

    /// <summary>
    ///     Runs one drain pass while keeping the lease alive. The lease is otherwise only renewed
    ///     between passes, so a pass outlasting it (a hung OpenFGA call is enough) would let another
    ///     replica start draining while this one is still applying — and the newest-wins ordering
    ///     only holds for a single drainer.
    /// </summary>
    private async Task<int> DrainOnceUnderLeaseAsync(
        TDbContext context,
        SealedFgaService fgaService,
        SealedFgaOptions opts,
        TimeProvider timeProvider,
        CancellationToken stoppingToken
    ) {
        if (!context.Database.IsRelational()) {
            return await SealedFgaOutboxDrainer.DrainOnceAsync(
                context,
                fgaService,
                opts.OutboxBatchSize,
                opts.OutboxMaxAttempts,
                timeProvider,
                stoppingToken
            );
        }

        using var pass = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var keepAlive = KeepLeaseAliveAsync(opts, timeProvider, pass);
        try {
            return await SealedFgaOutboxDrainer.DrainOnceAsync(
                context,
                fgaService,
                opts.OutboxBatchSize,
                opts.OutboxMaxAttempts,
                timeProvider,
                pass.Token
            );
        } finally {
            await pass.CancelAsync();
            await keepAlive;
        }
    }

    /// <summary>
    ///     Renews the lease every third of its duration for as long as <paramref name="pass" /> runs,
    ///     and cancels the pass as soon as a renewal fails or does not come back in time — at that
    ///     point this replica can no longer assume it is the only drainer. Never throws.
    /// </summary>
    private async Task KeepLeaseAliveAsync(
        SealedFgaOptions opts,
        TimeProvider timeProvider,
        CancellationTokenSource pass
    ) {
        var interval = opts.OutboxLeaseDuration / 3;
        while (!pass.IsCancellationRequested) {
            try {
                await Task.Delay(interval, timeProvider, pass.Token);

                // Its own scope: the pass is using the other DbContext, which is not thread-safe.
                using var scope = serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<TDbContext>();
                using var renewal = CancellationTokenSource.CreateLinkedTokenSource(pass.Token);
                renewal.CancelAfter(interval);
                if (await SealedFgaOutboxLeaseManager.TryAcquireOrRenewAsync(
                        context,
                        _holderId,
                        opts.OutboxLeaseDuration,
                        timeProvider,
                        renewal.Token
                    )) {
                    continue;
                }
            } catch (Exception) {
                if (pass.IsCancellationRequested) {
                    return;
                }
            }

            logger?.LogWarning(
                "SealedFGA outbox drainer could not renew its lease mid-pass and is abandoning the "
                + "pass; unsaved progress is re-applied (idempotently) by whichever replica drains next."
            );
            await pass.CancelAsync();
            return;
        }
    }

    private async Task<bool> TryAcquireOrRenewLeaseAsync(
        TDbContext context,
        SealedFgaOptions opts,
        TimeProvider timeProvider,
        CancellationToken ct
    ) =>
        // Non-relational providers (InMemory) are single-process; no lease needed (and
        // ExecuteUpdate would throw). Relational replicas compete for the lease row.
        !context.Database.IsRelational()
        || await SealedFgaOutboxLeaseManager.TryAcquireOrRenewAsync(
            context,
            _holderId,
            opts.OutboxLeaseDuration,
            timeProvider,
            ct
        );
}
