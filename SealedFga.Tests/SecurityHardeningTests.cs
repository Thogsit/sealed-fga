using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OpenFga.Sdk.Client;
using SealedFga.Exceptions;
using SealedFga.Fga;
using SealedFga.Fga.Outbox;
using SealedFga.Middleware;
using SealedFga.Tests.Support;
using SealedFga.Util;
using Shouldly;
using Xunit;

namespace SealedFga.Tests;

/// <summary>
///     Regression cover for the hardening changes that need no OpenFGA server: string-ID validation,
///     outage-proof outbox retries, disconnected-update detection and error-body redaction.
/// </summary>
[Collection(GlobalCollection.Name)]
public class SecurityHardeningTests {
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]           // public wildcard: "user:*"
    [InlineData("acme#Member")] // userset: "agency:acme#Member"
    [InlineData("a:b")]
    [InlineData("a b")]
    [InlineData("a\tb")]
    public void String_ids_carrying_openfga_syntax_are_rejected(string? value)
        => Should.Throw<FormatException>(() => IdUtil.EnsureValidStringId(value));

    [Theory]
    [InlineData("alice")]
    [InlineData("auth0|5f7c8ec7c33c6c004bbafe82")]
    [InlineData("a.b-c_d@example.org")]
    public void Ordinary_string_ids_pass_through_unchanged(string value)
        => IdUtil.EnsureValidStringId(value).ShouldBe(value);

    [Fact]
    public void A_string_id_cannot_be_turned_into_a_wildcard_or_userset_tuple_subject() {
        Should.Throw<FormatException>(() => TestUserId.Parse("*"));
        // The constructor stays permissive (EF materializes through it); the tuple string does not.
        Should.Throw<FormatException>(() => new TestUserId("*").AsOpenFgaIdTupleString());
        Should.Throw<FormatException>(() => default(TestUserId).AsOpenFgaIdTupleString());
        new TestUserId("alice").AsOpenFgaIdTupleString().ShouldBe("testuser:alice");
    }

    [Fact]
    public async Task An_unreachable_openfga_never_parks_a_row() {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        var time = new FakeTimeProvider();
        const int maxAttempts = 2;

        // A revocation: parking it would leave the access granted for good.
        ctx.Outbox.Add(SealedFgaOutboxEntry.ForDelete("testuser:u", "can_view", "testobject:o"));
        await ctx.SaveChangesAsync();

        var unreachable = new SealedFgaService(
            new OpenFgaClient(new ClientConfiguration { ApiUrl = "http://127.0.0.1:1", MaxRetry = 0 }),
            Options.Create(new SealedFgaOptions())
        );

        for (var pass = 0; pass < maxAttempts + 2; pass++) {
            await SealedFgaOutboxDrainer.DrainOnceAsync(ctx, unreachable, 10, maxAttempts, time);
            time.Advance(SealedFgaOutboxDrainer.MaxBackoff);
        }

        ctx.ChangeTracker.Clear();
        var row = ctx.Outbox.Single();
        row.ProcessedAtUtc.ShouldBeNull();
        row.LastError.ShouldNotBeNull();
        row.Attempts.ShouldBeLessThan(maxAttempts);
        (await ctx.GetSealedFgaOutboxStatsAsync(maxAttempts, time)).ParkedCount.ShouldBe(0);
    }

    [Fact]
    public async Task Parked_rows_can_be_requeued() {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        const int maxAttempts = 3;

        var parked = SealedFgaOutboxEntry.ForDelete("testuser:u", "can_view", "testobject:o");
        parked.Attempts = maxAttempts;
        parked.NextAttemptUtc = DateTime.UtcNow.AddMinutes(5);
        var pending = SealedFgaOutboxEntry.ForWrite("testuser:u", "can_view", "testobject:p");
        pending.Attempts = 1;
        ctx.Outbox.AddRange(parked, pending);
        await ctx.SaveChangesAsync();

        (await ctx.RequeueParkedSealedFgaOutboxRowsAsync(maxAttempts)).ShouldBe(1);

        ctx.ChangeTracker.Clear();
        var requeued = ctx.Outbox.Single(e => e.Id == parked.Id);
        requeued.Attempts.ShouldBe(0);
        requeued.NextAttemptUtc.ShouldBeNull();
        ctx.Outbox.Single(e => e.Id == pending.Id).Attempts.ShouldBe(1);
    }

    [Fact]
    public async Task A_disconnected_update_is_recognised_and_a_tracked_change_is_not() {
        var (ctx, conn) = TestDbContext.CreateSqlite();
        using var _ = conn;
        var id = TestObjectId.New();
        ctx.Objects.Add(new TestObjectEntity { Id = id, ParentId = TestParentId.New() });
        await ctx.SaveChangesAsync();

        // Tracked change: EF knows the original owner, so the diff works.
        var tracked = ctx.Objects.Single();
        tracked.ParentId = TestParentId.New();
        SealedFgaSaveChangesProcessor.HasUnknownOriginalValues(ctx.Entry(tracked)).ShouldBeFalse();

        // Disconnected update: the new owner is reported as the original too.
        ctx.ChangeTracker.Clear();
        var detached = new TestObjectEntity { Id = id, ParentId = TestParentId.New() };
        ctx.Update(detached);
        SealedFgaSaveChangesProcessor.HasUnknownOriginalValues(ctx.Entry(detached)).ShouldBeTrue();
    }

    private static async Task<(int Status, string Body)> InvokeMiddleware(Exception toThrow, bool exposeDetails) {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        var middleware = new SealedFgaExceptionHandlerMiddleware(
            _ => throw toThrow,
            Options.Create(new SealedFgaOptions { ExposeErrorDetails = exposeDetails })
        );
        await middleware.InvokeAsync(ctx);
        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Error_bodies_do_not_describe_the_authorization_model_by_default() {
        var forbidden = new FgaForbiddenException("user:alice", "can_view", "secret:42");

        var (status, body) = await InvokeMiddleware(forbidden, exposeDetails: false);

        status.ShouldBe((int) HttpStatusCode.Forbidden);
        body.ShouldBe("Forbidden");
    }

    [Fact]
    public async Task Error_bodies_carry_the_detail_when_opted_in() {
        var forbidden = new FgaForbiddenException("user:alice", "can_view", "secret:42");

        var (_, body) = await InvokeMiddleware(forbidden, exposeDetails: true);

        body.ShouldContain("secret:42");
    }

    [Fact]
    public async Task A_malformed_id_maps_to_400() {
        var invalid = new FgaInvalidIdException(typeof(TestObjectId), new FormatException("bad guid"));

        var (status, body) = await InvokeMiddleware(invalid, exposeDetails: false);

        status.ShouldBe((int) HttpStatusCode.BadRequest);
        body.ShouldBe("Bad Request");
    }
}
