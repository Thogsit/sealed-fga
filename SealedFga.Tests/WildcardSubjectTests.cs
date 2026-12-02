using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using SealedFga.AuthModel;
using SealedFga.Exceptions;
using SealedFga.Fga;
using SealedFga.Fga.Outbox;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.Tests;

/// <summary>
///     <see cref="SealedFgaWildcard{TUserId}" />: the one way to name the public wildcard subject
///     <c>type:*</c>, while string IDs keep rejecting <c>*</c>.
/// </summary>
[Collection(GlobalCollection.Name)]
public class WildcardSubjectTests {
    private static readonly TestObjectId Object = TestObjectId.Parse("199e1e9e-52e4-45cb-93fc-bb0d43a1f11b");

    [Fact]
    public void Tuple_string_is_the_id_types_open_fga_type_with_a_star() {
        SealedFgaWildcard<TestUserId>.Instance.AsOpenFgaIdTupleString().ShouldBe("testuser:*");
        SealedFgaWildcard<TestObjectId>.Instance.AsOpenFgaIdTupleString().ShouldBe("testobject:*");
        SealedFgaWildcard<TestUserId>.Instance.ToString().ShouldBe("testuser:*");
    }

    [Fact]
    public void Equality_is_by_id_type() {
        ISealedFgaUser user = SealedFgaWildcard<TestUserId>.Instance;
        ISealedFgaUser sameUser = SealedFgaWildcard<TestUserId>.Instance with { };

        ReferenceEquals(user, sameUser).ShouldBeFalse();
        user.Equals(sameUser).ShouldBeTrue();
        user.GetHashCode().ShouldBe(sameUser.GetHashCode());
        user.Equals(SealedFgaWildcard<TestObjectId>.Instance).ShouldBeFalse();
        user.Equals(new TestUserId("alice")).ShouldBeFalse();
    }

    [Fact]
    public void String_ids_still_cannot_express_the_wildcard() {
        Should.Throw<FormatException>(() => TestUserId.Parse("*"));
        Should.Throw<FormatException>(() => new TestUserId("*").AsOpenFgaIdTupleString());
    }

    [Fact]
    public void Tuple_operations_with_the_wildcard_compare_by_value() {
        var set = new HashSet<SealedFgaTupleOperation> {
            SealedFgaTupleOperation.Of(SealedFgaWildcard<TestUserId>.Instance, TestObjectRelation.CanView, Object),
            SealedFgaTupleOperation.Of(SealedFgaWildcard<TestUserId>.Instance, TestObjectRelation.CanView, Object),
            SealedFgaTupleOperation.Of(new TestUserId("alice"), TestObjectRelation.CanView, Object),
        };

        set.Count.ShouldBe(2);
    }

    [Fact]
    public void Enqueue_stores_the_wildcard_subject() {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;

        ctx.EnqueueFgaWrite(SealedFgaWildcard<TestUserId>.Instance, TestObjectRelation.CanView, Object);

        var row = ctx.ChangeTracker.Entries<SealedFgaOutboxEntry>()
                     .Where(e => e.State == EntityState.Added)
                     .ShouldHaveSingleItem()
                     .Entity;
        row.TupleUser.ShouldBe("testuser:*");
        row.TupleObject.ShouldBe(Object.AsOpenFgaIdTupleString());
    }

    [Fact]
    public void Forbidden_message_names_the_wildcard() {
        var ex = new FgaForbiddenException(SealedFgaWildcard<TestUserId>.Instance, TestObjectRelation.CanView, Object);

        ex.Message.ShouldContain("'testuser:*'");
    }
}
