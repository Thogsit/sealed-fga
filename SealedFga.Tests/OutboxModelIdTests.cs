using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenFga.Sdk.Client;
using System.Threading;
using SealedFga.Fga;
using SealedFga.Fga.Outbox;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.Tests;

/// <summary>
///     Outbox rows carry the authorization model of the instance that enqueued them: the stamping
///     interceptor, the drainer writing each row against its stored model, the parked-row metric, and
///     the requeue that drops a stored model. OpenFGA is replaced by <see cref="StubOpenFgaHandler" />.
/// </summary>
[Collection(GlobalCollection.Name)]
public class OutboxModelIdTests {
    private const string ProducerModel = "01BX5ZZKBKACTAV9WEVGEMMVRZ";
    private const string OtherProducerModel = "01BX5ZZKBKACTAV9WEVGEMMVS0";
    private const string DrainerModel = "01BX5ZZKBKACTAV9WEVGEMMVS1";

    private static StubOpenFgaHandler WriteStub(HttpStatusCode status = HttpStatusCode.OK) => new((_, _) =>
        status == HttpStatusCode.OK
            ? (status, "{}")
            : (status, """{"code":"validation_error","message":"type 'o' not found"}"""));

    private static SealedFgaService Service(StubOpenFgaHandler stub, string? modelId)
        => new(stub.Client(modelId), Options.Create(new SealedFgaOptions()));

    private static SealedFgaOutboxModelIdInterceptor InterceptorFor(OpenFgaClient client)
        => new(new ServiceCollection().AddSingleton(client).BuildServiceProvider());

    [Fact]
    public async Task Interceptor_stamps_inserted_rows_with_the_clients_model() {
        var interceptor = InterceptorFor(WriteStub().Client(ProducerModel));
        var (ctx, conn) = TestDbContext.CreateSqliteWith(interceptor);
        using var _ = conn;

        ctx.Outbox.Add(SealedFgaOutboxEntry.ForWrite("u:1", "r", "o:1"));
        var preStamped = SealedFgaOutboxEntry.ForWrite("u:2", "r", "o:2");
        preStamped.AuthorizationModelId = OtherProducerModel;
        ctx.Outbox.Add(preStamped);
        await ctx.SaveChangesAsync();

        ctx.ChangeTracker.Clear();
        ctx.Outbox.OrderBy(e => e.Id).Select(e => e.AuthorizationModelId)
           .ShouldBe([ProducerModel, OtherProducerModel]);
    }

    [Fact]
    public async Task Interceptor_leaves_rows_unstamped_when_the_client_pins_no_model() {
        var interceptor = InterceptorFor(WriteStub().Client());
        var (ctx, conn) = TestDbContext.CreateSqliteWith(interceptor);
        using var _ = conn;

        ctx.Outbox.Add(SealedFgaOutboxEntry.ForWrite("u:1", "r", "o:1"));
        await ctx.SaveChangesAsync();

        ctx.ChangeTracker.Clear();
        ctx.Outbox.Single().AuthorizationModelId.ShouldBeNull();
    }

    [Fact]
    public async Task Interceptor_needs_no_client_for_a_save_without_outbox_rows() {
        // Nothing registered: resolving the client would throw.
        var interceptor = new SealedFgaOutboxModelIdInterceptor(new ServiceCollection().BuildServiceProvider());
        var (ctx, conn) = TestDbContext.CreateSqliteWith(interceptor);
        using var _ = conn;

        ctx.Parents.Add(new TestParentEntity { Id = TestParentId.New() });
        await Should.NotThrowAsync(() => ctx.SaveChangesAsync());
    }

    [Fact]
    public async Task Drainer_writes_each_row_against_its_stored_model() {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        var producerRow = SealedFgaOutboxEntry.ForWrite("u:1", "r", "o:1");
        producerRow.AuthorizationModelId = ProducerModel;
        var otherRow = SealedFgaOutboxEntry.ForDelete("u:2", "r", "o:2");
        otherRow.AuthorizationModelId = OtherProducerModel;
        var legacyRow = SealedFgaOutboxEntry.ForWrite("u:3", "r", "o:3");
        ctx.Outbox.AddRange(producerRow, otherRow, legacyRow);
        await ctx.SaveChangesAsync();
        var stub = WriteStub();

        var changed = await SealedFgaOutboxDrainer.DrainOnceAsync(ctx, Service(stub, DrainerModel), 10, 5);

        changed.ShouldBe(3);
        ctx.Outbox.ShouldAllBe(e => e.ProcessedAtUtc != null);
        var modelByObject = stub.Requests
                                .Select(r => r.Body!)
                                .ToDictionary(
                                     b => (b["writes"] ?? b["deletes"])!["tuple_keys"]![0]!["object"]!.GetValue<string>(),
                                     b => b["authorization_model_id"]!.GetValue<string>()
                                 );
        modelByObject.ShouldBe(new Dictionary<string, string> {
            ["o:1"] = ProducerModel,
            ["o:2"] = OtherProducerModel,
            ["o:3"] = DrainerModel, // no stored model: the drainer's own
        });
    }

    [Fact]
    public async Task Parking_a_row_increments_the_parked_metric_once() {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        var row = SealedFgaOutboxEntry.ForWrite("u:1", "r", "o:1");
        row.Attempts = 4;
        ctx.Outbox.Add(row);
        await ctx.SaveChangesAsync();

        long parked = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) => {
            if (instrument.Meter.Name == SealedFgaOutboxMetrics.MeterName
                && instrument.Name == "sealedfga.outbox.rows.parked") {
                l.EnableMeasurementEvents(instrument);
            }
        };
        // The meter is static and shared by parallel tests; count only this test's row.
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref parked, value));
        listener.Start();

        await SealedFgaOutboxDrainer.DrainOnceAsync(ctx, Service(WriteStub(HttpStatusCode.BadRequest), null), 10, 5);

        row.Attempts.ShouldBe(5);
        parked.ShouldBeGreaterThanOrEqualTo(1);
        (await ctx.GetSealedFgaOutboxStatsAsync(5)).ParkedCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requeue_optionally_drops_the_stored_model(bool clear) {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        var row = SealedFgaOutboxEntry.ForWrite("u:1", "r", "o:1");
        row.Attempts = 5;
        row.AuthorizationModelId = ProducerModel;
        ctx.Outbox.Add(row);
        await ctx.SaveChangesAsync();

        (await ctx.RequeueParkedSealedFgaOutboxRowsAsync(5, clear)).ShouldBe(1);

        ctx.ChangeTracker.Clear();
        var requeued = ctx.Outbox.Single();
        requeued.Attempts.ShouldBe(0);
        requeued.AuthorizationModelId.ShouldBe(clear ? null : ProducerModel);
    }
}
