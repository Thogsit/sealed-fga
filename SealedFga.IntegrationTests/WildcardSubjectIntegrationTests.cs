using System;
using System.Threading.Tasks;
using OpenFga.Sdk.Client.Model;
using SealedFga.AuthModel;
using SealedFga.Fga;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.IntegrationTests;

/// <summary>
///     The public wildcard subject (<see cref="SealedFgaWildcard{TUserId}" />) against a real OpenFGA
///     server: it must produce a tuple OpenFGA accepts as <c>testuser:*</c>, grant every user of the
///     type, and be removable through the same typed paths.
/// </summary>
[Collection(OpenFgaCollection.Name)]
[Trait("Category", "Integration")]
public class WildcardSubjectIntegrationTests(OpenFgaFixture fga) {
    private static readonly ObjRelation CanView = new("can_view");
    private static SealedFgaWildcard<TestUserId> AnyUser => SealedFgaWildcard<TestUserId>.Instance;

    [Fact]
    public async Task Wildcard_write_grants_any_user_until_deleted() {
        var obj = TestObjectId.New();
        var stranger = new TestUserId($"stranger-{Guid.NewGuid():N}");

        (await fga.Service.CheckAsync(stranger, CanView, obj)).ShouldBeFalse();

        await fga.Service.WriteAsync(AnyUser, CanView, obj);

        var stored = await fga.Client.Read(new ClientReadRequest { Object = obj.AsOpenFgaIdTupleString() });
        stored.Tuples.ShouldHaveSingleItem().Key.User.ShouldBe("testuser:*");
        (await fga.Service.CheckAsync(stranger, CanView, obj)).ShouldBeTrue();

        await fga.Service.DeleteAsync(AnyUser, CanView, obj);

        (await fga.Service.CheckAsync(stranger, CanView, obj)).ShouldBeFalse();
    }

    [Fact]
    public async Task Wildcard_round_trips_through_batch_operations_and_list_users() {
        var obj = TestObjectId.New();
        var stranger = new TestUserId($"stranger-{Guid.NewGuid():N}");

        await fga.Service.WriteAsync([SealedFgaTupleOperation.Of(AnyUser, CanView, obj)]);

        (await fga.Service.CheckAsync(stranger, CanView, obj)).ShouldBeTrue();
        var listed = await fga.Service.ListUsersAsync<TestObjectId, TestUserId>(obj, CanView);
        listed.HasWildcard.ShouldBeTrue();
        listed.Users.ShouldBeEmpty();

        await fga.Service.DeleteAsync([SealedFgaTupleOperation.Of(AnyUser, CanView, obj)]);

        (await fga.Service.CheckAsync(stranger, CanView, obj)).ShouldBeFalse();
        (await fga.Service.ListUsersAsync<TestObjectId, TestUserId>(obj, CanView)).HasWildcard.ShouldBeFalse();
    }

    [Fact]
    public async Task Purging_the_object_removes_its_wildcard_grant() {
        var obj = TestObjectId.New();
        await fga.Service.WriteAsync(AnyUser, CanView, obj);

        await fga.Service.DeleteObjectFromOpenFgaIncludingAllRelations(obj);

        (await fga.Client.Read(new ClientReadRequest { Object = obj.AsOpenFgaIdTupleString() }))
            .Tuples.ShouldBeEmpty();
    }

    [Fact]
    public async Task Purging_one_user_leaves_the_wildcard_grant_in_place() {
        var obj = TestObjectId.New();
        var purged = new TestUserId($"purged-{Guid.NewGuid():N}");
        await fga.Service.WriteAsync(AnyUser, CanView, obj);
        await fga.Service.WriteAsync(purged, CanView, obj);

        await fga.Service.DeleteObjectFromOpenFgaIncludingAllRelations(purged);

        var stored = await fga.Client.Read(new ClientReadRequest { Object = obj.AsOpenFgaIdTupleString() });
        stored.Tuples.ShouldHaveSingleItem().Key.User.ShouldBe("testuser:*");

        await fga.Service.DeleteAsync(AnyUser, CanView, obj);
    }
}
