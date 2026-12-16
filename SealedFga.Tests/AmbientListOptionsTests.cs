using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenFga.Sdk.Model;
using SealedFga.AuthModel;
using SealedFga.Fga;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.Tests;

/// <summary>
///     The list side of <see cref="ISealedFgaAmbientOptionsProvider" />: the default hook, the merge into
///     <c>ListObjects</c> and its streamed variant, the run-time resolution the list binder uses, and the
///     max-results warning. OpenFGA is replaced by <see cref="StubOpenFgaHandler" />.
/// </summary>
[Collection(GlobalCollection.Name)]
public class AmbientListOptionsTests {
    /// <summary>Shaped like a generated relation class, so the run-time lookup can find its constants.</summary>
    public sealed class ListHookObjectPermissions(string val) : SealedFgaRelation(val), ISealedFgaRelation<TestObjectId> {
        public static readonly ListHookObjectPermissions can_list = new("can_list");

        public static bool TryFromOpenFgaString(
            string? openFgaString,
            [NotNullWhen(true)] out ListHookObjectPermissions? relation
        ) {
            relation = openFgaString == "can_list" ? can_list : null;
            return relation is not null;
        }
    }

    private sealed class ParentRelation(string val) : SealedFgaRelation(val), ISealedFgaRelation<TestParentId>;

    private static readonly TestParentId Parent = TestParentId.New();

    /// <summary>Grants a contextual <c>Member</c> on <see cref="Parent" /> on every list, recording what it was asked.</summary>
    private sealed class RecordingListProvider : ISealedFgaAmbientOptionsProvider {
        public List<(ISealedFgaUser User, object Relation)> ListCalls { get; } = [];

        public ValueTask<SealedFgaQueryOptions?> GetCheckOptionsAsync<TObjId>(
            ISealedFgaUser user,
            ISealedFgaRelation<TObjId> relation,
            TObjId objectId,
            CancellationToken cancellationToken = default
        ) where TObjId : ISealedFgaTypeId<TObjId>
            => ValueTask.FromResult<SealedFgaQueryOptions?>(null);

        public ValueTask<SealedFgaQueryOptions?> GetListOptionsAsync<TObjId>(
            ISealedFgaUser user,
            ISealedFgaRelation<TObjId> relation,
            CancellationToken cancellationToken = default
        ) where TObjId : ISealedFgaTypeId<TObjId> {
            ListCalls.Add((user, relation));
            return ValueTask.FromResult<SealedFgaQueryOptions?>(new SealedFgaQueryOptions {
                ContextualTuples = [SealedFgaContextualTuple.Of(user, new ParentRelation("Member"), Parent)],
            });
        }
    }

    /// <summary>Implements only the check hook, as every provider written before the list hook existed.</summary>
    private sealed class CheckOnlyProvider : ISealedFgaAmbientOptionsProvider {
        public ValueTask<SealedFgaQueryOptions?> GetCheckOptionsAsync<TObjId>(
            ISealedFgaUser user,
            ISealedFgaRelation<TObjId> relation,
            TObjId objectId,
            CancellationToken cancellationToken = default
        ) where TObjId : ISealedFgaTypeId<TObjId>
            => ValueTask.FromResult<SealedFgaQueryOptions?>(null);
    }

    private static StubOpenFgaHandler ListStub(params TestObjectId[] objects) => new((path, _) => path switch {
        _ when path.EndsWith("/streamed-list-objects") => (HttpStatusCode.OK, string.Join(
            "\n",
            objects.Select(o => new JsonObject { ["result"] = new JsonObject { ["object"] = o.AsOpenFgaIdTupleString() } }
                .ToJsonString())
        )),
        _ when path.EndsWith("/list-objects") => (HttpStatusCode.OK, new JsonObject {
            ["objects"] = new JsonArray(objects.Select(o => (JsonNode) o.AsOpenFgaIdTupleString()).ToArray()),
        }.ToJsonString()),
        _ => (HttpStatusCode.NotFound, "{}"),
    });

    private static SealedFgaService Service(
        StubOpenFgaHandler stub,
        ISealedFgaAmbientOptionsProvider? provider,
        SealedFgaOptions? options = null,
        ILogger<SealedFgaService>? logger = null
    ) => new(stub.Client(), Options.Create(options ?? new SealedFgaOptions()), null, provider, logger);

    private static List<string> SentContextualUsers(JsonNode? body)
        => body?["contextual_tuples"]?["tuple_keys"]?.AsArray().Select(t => t!["user"]!.GetValue<string>()).ToList() ?? [];

    [Fact]
    public async Task Default_list_hook_contributes_nothing() {
        var provider = new CheckOnlyProvider();

        (await ((ISealedFgaAmbientOptionsProvider) provider).GetListOptionsAsync(
            TestUserId.Parse("alice"),
            ListHookObjectPermissions.can_list
        )).ShouldBeNull();
    }

    [Fact]
    public async Task ListObjects_sends_the_ambient_list_tuples() {
        var obj = TestObjectId.New();
        var stub = ListStub(obj);
        var provider = new RecordingListProvider();
        var user = TestUserId.Parse("alice");

        var listed = await Service(stub, provider).ListObjectsAsync(user, ListHookObjectPermissions.can_list);

        listed.ShouldBe([obj]);
        provider.ListCalls.ShouldHaveSingleItem().Relation.ShouldBeSameAs(ListHookObjectPermissions.can_list);
        SentContextualUsers(stub.Requests.Single().Body).ShouldBe(["testuser:alice"]);
    }

    [Fact]
    public async Task Ambient_and_per_call_list_tuples_are_unioned_and_deduplicated() {
        var stub = ListStub();
        var user = TestUserId.Parse("alice");
        var perCall = new SealedFgaQueryOptions {
            ContextualTuples = [
                SealedFgaContextualTuple.Of(user, new ParentRelation("Member"), Parent),
                SealedFgaContextualTuple.Of(TestUserId.Parse("bob"), new ParentRelation("Member"), Parent),
            ],
        };

        await Service(stub, new RecordingListProvider()).ListObjectsAsync(user, ListHookObjectPermissions.can_list, perCall);

        SentContextualUsers(stub.Requests.Single().Body).ShouldBe(["testuser:alice", "testuser:bob"]);
    }

    [Fact]
    public async Task StreamListObjects_sends_the_ambient_list_tuples_and_yields_every_object() {
        TestObjectId[] objects = [TestObjectId.New(), TestObjectId.New(), TestObjectId.New()];
        var stub = ListStub(objects);
        var user = TestUserId.Parse("alice");

        var streamed = new List<TestObjectId>();
        await foreach (var id in Service(stub, new RecordingListProvider())
                          .StreamListObjectsAsync(user, ListHookObjectPermissions.can_list)) {
            streamed.Add(id);
        }

        streamed.ShouldBe(objects);
        var request = stub.Requests.Single();
        request.Path.ShouldEndWith("/streamed-list-objects");
        SentContextualUsers(request.Body).ShouldBe(["testuser:alice"]);
    }

    [Fact]
    public async Task Raw_list_resolution_hands_the_provider_the_generated_constant_and_typed_user() {
        var provider = new RecordingListProvider();
        var service = Service(ListStub(), provider);

        var options = await service.ResolveEffectiveListOptionsAsync(
            typeof(TestObjectId),
            "testuser:alice",
            "can_list",
            null,
            CancellationToken.None
        );

        options.ShouldNotBeNull().ContextualTuples.ShouldNotBeNull().Count.ShouldBe(1);
        var (user, relation) = provider.ListCalls.ShouldHaveSingleItem();
        user.ShouldBe(TestUserId.Parse("alice"));
        relation.ShouldBeSameAs(ListHookObjectPermissions.can_list);
    }

    [Fact]
    public async Task Raw_list_resolution_keeps_userset_subjects_raw() {
        var provider = new RecordingListProvider();
        var subject = $"{Parent.AsOpenFgaIdTupleString()}#Member";

        await Service(ListStub(), provider)
             .ResolveEffectiveListOptionsAsync(typeof(TestObjectId), subject, "can_list", null, CancellationToken.None);

        provider.ListCalls.ShouldHaveSingleItem().User.AsOpenFgaIdTupleString().ShouldBe(subject);
    }

    [Fact]
    public async Task Raw_list_resolution_skips_the_provider_for_an_undeclared_relation() {
        var provider = new RecordingListProvider();
        var perCall = new SealedFgaQueryOptions { Consistency = ConsistencyPreference.HIGHERCONSISTENCY };

        var options = await Service(ListStub(), provider).ResolveEffectiveListOptionsAsync(
            typeof(TestObjectId),
            "testuser:alice",
            "no_such_relation",
            perCall,
            CancellationToken.None
        );

        options.ShouldBeSameAs(perCall);
        provider.ListCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_list_at_the_configured_cap_logs_a_warning() {
        var logger = new RecordingLogger();
        var stub = ListStub(TestObjectId.New(), TestObjectId.New());
        var service = Service(stub, null, new SealedFgaOptions { ListObjectsMaxResults = 2 }, logger);

        await service.ListObjectsAsync(TestUserId.Parse("alice"), ListHookObjectPermissions.can_list);

        logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public async Task A_list_below_the_cap_or_with_the_check_disabled_logs_nothing(int maxResults) {
        var logger = new RecordingLogger();
        var stub = ListStub(TestObjectId.New(), TestObjectId.New());
        var service = Service(stub, null, new SealedFgaOptions { ListObjectsMaxResults = maxResults }, logger);

        await service.ListObjectsAsync(TestUserId.Parse("alice"), ListHookObjectPermissions.can_list);

        logger.Entries.ShouldBeEmpty();
    }

    private sealed class RecordingLogger : ILogger<SealedFgaService> {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public System.IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            System.Exception? exception,
            System.Func<TState, System.Exception?, string> formatter
        ) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
