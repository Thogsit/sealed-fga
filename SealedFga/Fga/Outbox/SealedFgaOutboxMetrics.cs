using System.Diagnostics.Metrics;

namespace SealedFga.Fga.Outbox;

/// <summary>
///     The outbox's <see cref="System.Diagnostics.Metrics" /> instruments, published on the
///     <see cref="MeterName" /> meter (subscribe with OpenTelemetry's <c>AddMeter</c> or <c>dotnet-counters</c>).
///     The current parked backlog is a database query, not a metric: read
///     <see cref="SealedFgaOutboxStats.ParkedCount" /> via <c>GetSealedFgaOutboxStatsAsync</c>.
/// </summary>
public static class SealedFgaOutboxMetrics {
    /// <summary>The name of the meter the outbox instruments are published on.</summary>
    public const string MeterName = "SealedFga.Outbox";

    private static readonly Meter Meter = new(MeterName);

    /// <summary>
    ///     <c>sealedfga.outbox.rows.parked</c>: rows that just reached <see cref="SealedFgaOptions.OutboxMaxAttempts" />
    ///     rejections and stopped being retried. Any increase means the database and OpenFGA may have diverged.
    /// </summary>
    internal static readonly Counter<long> RowsParked = Meter.CreateCounter<long>(
        "sealedfga.outbox.rows.parked",
        unit: "{row}",
        description: "Outbox rows parked after exhausting their attempts."
    );
}
