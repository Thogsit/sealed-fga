using System.Collections.Generic;
using SealedFga.Fga;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.Tests;

/// <summary>
///     Value-equality contract of <see cref="SealedFgaContextualTuple" />: two tuples are equal iff
///     their <c>(user, relation, object)</c> triplets are, so consumer tests can use
///     <c>ContextualTuples.Contains(...)</c> without default struct equality.
/// </summary>
[Collection(GlobalCollection.Name)]
public class ContextualTupleEqualityTests {
    private static readonly TestUserId User = new("alice");
    private static readonly TestObjectId Object = TestObjectId.Parse("199e1e9e-52e4-45cb-93fc-bb0d43a1f11b");

    [Fact]
    public void Same_triplet_from_distinct_id_instances_is_equal() {
        var left = SealedFgaContextualTuple.Of(new TestUserId("alice"), TestObjectRelation.CanView, Object);
        var right = SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, TestObjectId.Parse(Object.ToString()));

        left.Equals(right).ShouldBeTrue();
        left.Equals((object)right).ShouldBeTrue();
        (left == right).ShouldBeTrue();
        (left != right).ShouldBeFalse();
        left.GetHashCode().ShouldBe(right.GetHashCode());
    }

    [Fact]
    public void Differing_user_relation_or_object_is_unequal() {
        var tuple = SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, Object);

        (tuple == SealedFgaContextualTuple.Of(new TestUserId("bob"), TestObjectRelation.CanView, Object)).ShouldBeFalse();
        (tuple == SealedFgaContextualTuple.Of(User, TestObjectRelation.CanEdit, Object)).ShouldBeFalse();
        (tuple == SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, TestObjectId.New())).ShouldBeFalse();
        (tuple != SealedFgaContextualTuple.Of(new TestUserId("bob"), TestObjectRelation.CanView, Object)).ShouldBeTrue();
        tuple.Equals("not a tuple").ShouldBeFalse();
    }

    [Fact]
    public void List_contains_and_hash_set_use_value_equality() {
        var list = new List<SealedFgaContextualTuple> {
            SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, Object),
        };
        list.Contains(SealedFgaContextualTuple.Of(new TestUserId("alice"), TestObjectRelation.CanView, Object)).ShouldBeTrue();
        list.Contains(SealedFgaContextualTuple.Of(User, TestObjectRelation.CanEdit, Object)).ShouldBeFalse();

        var set = new HashSet<SealedFgaContextualTuple> {
            SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, Object),
            SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, Object),
            SealedFgaContextualTuple.Of(User, TestObjectRelation.CanEdit, Object),
        };
        set.Count.ShouldBe(2);
    }

    [Fact]
    public void Default_instance_equals_itself_but_not_a_real_tuple() {
        var tuple = SealedFgaContextualTuple.Of(User, TestObjectRelation.CanView, Object);

        (default(SealedFgaContextualTuple) == default(SealedFgaContextualTuple)).ShouldBeTrue();
        (default(SealedFgaContextualTuple) == tuple).ShouldBeFalse();
        Should.NotThrow(() => default(SealedFgaContextualTuple).GetHashCode());
    }
}
