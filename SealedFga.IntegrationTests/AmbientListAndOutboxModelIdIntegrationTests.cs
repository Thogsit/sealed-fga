using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenFga.Sdk.Client;
using OpenFga.Sdk.Client.Model;
using OpenFga.Sdk.Model;
using SealedFga;
using SealedFga.AuthModel;
using SealedFga.Fga;
using SealedFga.Fga.Outbox;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.IntegrationTests;

/// <summary>
///     Against a real OpenFGA server, in a store of its own holding two model versions:
///     <list type="bullet">
///         <item>
///             an ambient contextual tuple gates an <b>intersection</b> relation identically on Check,
///             ListObjects and the streamed ListObjects, and its absence denies on all three;
///         </item>
///         <item>
///             an outbox row is written against the model stored on it, not the drainer's: the newer
///             model adds a relation the drainer's older model rejects.
///         </item>
///     </list>
/// </summary>
[Collection(OpenFgaCollection.Name)]
[Trait("Category", "Integration")]
public class AmbientListAndOutboxModelIdIntegrationTests(OpenFgaFixture fga) : IAsyncLifetime {
    // testobject.can_read = viewer AND Member from OwnedBy: a stored viewer grant alone is not enough.
    private const string OlderModelJson =
        """
        [
          { "type": "testuser" },
          {
            "type": "testparent",
            "relations": { "Member": { "this": {} } },
            "metadata": { "relations": { "Member": { "directly_related_user_types": [ { "type": "testuser" } ] } } }
          },
          {
            "type": "testobject",
            "relations": {
              "OwnedBy": { "this": {} },
              "viewer": { "this": {} },
              "can_read": { "intersection": { "child": [
                { "computedUserset": { "relation": "viewer" } },
                { "tupleToUserset": {
                  "tupleset": { "relation": "OwnedBy" },
                  "computedUserset": { "relation": "Member" }
                } }
              ] } }
            },
            "metadata": { "relations": {
              "OwnedBy": { "directly_related_user_types": [ { "type": "testparent" } ] },
              "viewer": { "directly_related_user_types": [ { "type": "testuser" } ] }
            } }
          }
        ]
        """;

    private OpenFgaClient _olderModelClient = null!;
    private OpenFgaClient _newerModelClient = null!;

    public async ValueTask InitializeAsync() {
        var bootstrap = new OpenFgaClient(new ClientConfiguration { ApiUrl = fga.ApiUrl });
        var store = await bootstrap.CreateStore(new ClientCreateStoreRequest { Name = "sealedfga-list-and-model-id" });
        var storeClient = new OpenFgaClient(new ClientConfiguration { ApiUrl = fga.ApiUrl, StoreId = store.Id });

        var older = JsonSerializer.Deserialize<List<TypeDefinition>>(OlderModelJson)!;
        var olderId = (await storeClient.WriteAuthorizationModel(
            new ClientWriteAuthorizationModelRequest { SchemaVersion = "1.1", TypeDefinitions = older }
        )).AuthorizationModelId;

        // The newer model adds testobject.editor.
        var newer = JsonSerializer.Deserialize<List<TypeDefinition>>(OlderModelJson)!;
        var obj = newer.Single(t => t.Type == "testobject");
        obj.Relations!["editor"] = new Userset { This = new object() };
        obj.Metadata!.Relations!["editor"] = new RelationMetadata {
            DirectlyRelatedUserTypes = [new RelationReference { Type = "testuser" }],
        };
        var newerId = (await storeClient.WriteAuthorizationModel(
            new ClientWriteAuthorizationModelRequest { SchemaVersion = "1.1", TypeDefinitions = newer }
        )).AuthorizationModelId;

        _olderModelClient = ClientFor(store.Id, olderId);
        _newerModelClient = ClientFor(store.Id, newerId);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private OpenFgaClient ClientFor(string storeId, string modelId) => new(new ClientConfiguration {
        ApiUrl = fga.ApiUrl,
        StoreId = storeId,
        AuthorizationModelId = modelId,
    });

    private SealedFgaService ServiceOn(OpenFgaClient client, ISealedFgaAmbientOptionsProvider? provider = null)
        => new(client, Options.Create(new SealedFgaOptions()), null, provider);

    /// <summary>Contributes a contextual <c>Member</c> of one parent on both the check and the list hook.</summary>
    private sealed class MembershipProvider(TestParentId parent) : ISealedFgaAmbientOptionsProvider {
        private SealedFgaQueryOptions MemberOf(ISealedFgaUser user) => new() {
            ContextualTuples = [SealedFgaContextualTuple.Of(user, new ParentRelation("Member"), parent)],
        };

        public ValueTask<SealedFgaQueryOptions?> GetCheckOptionsAsync<TObjId>(
            ISealedFgaUser user,
            ISealedFgaRelation<TObjId> relation,
            TObjId objectId,
            CancellationToken cancellationToken = default
        ) where TObjId : ISealedFgaTypeId<TObjId>
            => ValueTask.FromResult<SealedFgaQueryOptions?>(MemberOf(user));

        public ValueTask<SealedFgaQueryOptions?> GetListOptionsAsync<TObjId>(
            ISealedFgaUser user,
            ISealedFgaRelation<TObjId> relation,
            CancellationToken cancellationToken = default
        ) where TObjId : ISealedFgaTypeId<TObjId>
            => ValueTask.FromResult<SealedFgaQueryOptions?>(MemberOf(user));
    }

    private static async Task<List<TestObjectId>> Collect(IAsyncEnumerable<TestObjectId> stream) {
        var list = new List<TestObjectId>();
        await foreach (var id in stream) {
            list.Add(id);
        }

        return list;
    }

    [Fact]
    public async Task Ambient_contextual_tuple_gates_an_intersection_on_check_list_and_stream() {
        var parent = TestParentId.New();
        var obj = TestObjectId.New();
        var user = new TestUserId("intersection-reader");
        var canRead = new ObjRelation("can_read");
        await ServiceOn(_olderModelClient).WriteAsync([
            SealedFgaTupleOperation.Of(parent, new ObjRelation("OwnedBy"), obj),
            SealedFgaTupleOperation.Of(user, new ObjRelation("viewer"), obj),
        ]);

        // Stored viewer alone does not satisfy the intersection.
        var plain = ServiceOn(_olderModelClient);
        (await plain.CheckAsync(user, canRead, obj)).ShouldBeFalse();
        (await plain.ListObjectsAsync(user, canRead)).ShouldBeEmpty();
        (await Collect(plain.StreamListObjectsAsync(user, canRead))).ShouldBeEmpty();

        // The ambient Member supplies the second leg on all three paths.
        var withAmbient = ServiceOn(_olderModelClient, new MembershipProvider(parent));
        (await withAmbient.CheckAsync(user, canRead, obj)).ShouldBeTrue();
        (await withAmbient.ListObjectsAsync(user, canRead)).ShouldBe([obj]);
        (await Collect(withAmbient.StreamListObjectsAsync(user, canRead))).ShouldBe([obj]);
    }

    [Fact]
    public async Task Drainer_on_the_older_model_writes_a_row_stamped_with_the_newer_model() {
        var obj = TestObjectId.New();
        var user = new TestUserId("newer-model-editor");
        var (ctx, conn) = TestDbContext.CreateSqliteWith(
            new SealedFgaOutboxModelIdInterceptor(new ServiceCollection().AddSingleton(_newerModelClient).BuildServiceProvider())
        );
        using var _ = conn;

        ctx.Outbox.Add(SealedFgaOutboxEntry.ForWrite(user.AsOpenFgaIdTupleString(), "editor", obj.AsOpenFgaIdTupleString()));
        await ctx.SaveChangesAsync();
        ctx.Outbox.Single().AuthorizationModelId.ShouldBe(_newerModelClient.AuthorizationModelId);

        var changed = await SealedFgaOutboxDrainer.DrainOnceAsync(ctx, ServiceOn(_olderModelClient), 10, 5);

        changed.ShouldBe(1);
        var row = ctx.Outbox.Single();
        row.ProcessedAtUtc.ShouldNotBeNull();
        row.Attempts.ShouldBe(0);
        (await ServiceOn(_newerModelClient).CheckAsync(user, new ObjRelation("editor"), obj)).ShouldBeTrue();
    }

    [Fact]
    public async Task Drainer_on_the_older_model_rejects_the_same_row_without_a_stored_model() {
        var obj = TestObjectId.New();
        var user = new TestUserId("legacy-row-editor");
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;

        ctx.Outbox.Add(SealedFgaOutboxEntry.ForWrite(user.AsOpenFgaIdTupleString(), "editor", obj.AsOpenFgaIdTupleString()));
        await ctx.SaveChangesAsync();

        await SealedFgaOutboxDrainer.DrainOnceAsync(ctx, ServiceOn(_olderModelClient), 10, 5);

        var row = ctx.Outbox.Single();
        row.ProcessedAtUtc.ShouldBeNull();
        row.Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task Rows_rejected_max_attempts_times_show_up_as_parked() {
        var obj = TestObjectId.New();
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        var row = SealedFgaOutboxEntry.ForWrite("testuser:parked", "editor", obj.AsOpenFgaIdTupleString());
        row.Attempts = 4;
        ctx.Outbox.Add(row);
        await ctx.SaveChangesAsync();

        await SealedFgaOutboxDrainer.DrainOnceAsync(ctx, ServiceOn(_olderModelClient), 10, 5);

        (await ctx.GetSealedFgaOutboxStatsAsync(5)).ParkedCount.ShouldBe(1);
    }
}
