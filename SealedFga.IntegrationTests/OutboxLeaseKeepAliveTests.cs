using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenFga.Sdk.Client;
using SealedFga.Fga;
using SealedFga.Fga.Outbox;
using SealedFga.Tests.Support;
using Shouldly;
using Xunit;

namespace SealedFga.IntegrationTests;

/// <summary>
///     A drain pass that outlasts the lease (here: an OpenFGA that accepts the connection and never
///     answers) must not let a second replica start draining alongside it — the newest-wins
///     ordering only holds for a single drainer.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OutboxLeaseKeepAliveTests(PostgresFixture pg) : IClassFixture<PostgresFixture> {
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task The_lease_is_kept_while_a_pass_hangs_on_openfga() {
        await using var ctx = await pg.CreateCleanContextAsync();
        ctx.Outbox.Add(SealedFgaOutboxEntry.ForWrite("testuser:u", "can_view", $"testobject:{Guid.NewGuid()}"));
        await ctx.SaveChangesAsync();

        // Accepts TCP connections (kernel backlog) but never reads or replies.
        using var blackHole = new TcpListener(IPAddress.Loopback, 0);
        blackHole.Start();
        var hangingService = new SealedFgaService(
            new OpenFgaClient(new ClientConfiguration {
                ApiUrl = $"http://127.0.0.1:{((IPEndPoint) blackHole.LocalEndpoint).Port}",
                StoreId = "01HZZZZZZZZZZZZZZZZZZZZZZZ",
            }),
            Options.Create(new SealedFgaOptions())
        );

        var services = new ServiceCollection();
        services.AddScoped(_ => pg.CreateContext());
        services.AddScoped(_ => hangingService);
        await using var provider = services.BuildServiceProvider();
        var options = Options.Create(new SealedFgaOptions {
            RunOutboxDrainer = true,
            OutboxLeaseDuration = LeaseDuration,
        });
        using var drainer = new SealedFgaOutboxHostedService<TestDbContext>(provider, options, new SealedFgaOutboxSignal());
        await drainer.StartAsync(CancellationToken.None);

        try {
            // Well past the point where an unrenewed lease would have lapsed.
            await Task.Delay(LeaseDuration * 2.5);

            await using var rival = pg.CreateContext();
            var rivalTookOver = await SealedFgaOutboxLeaseManager.TryAcquireOrRenewAsync(
                rival,
                "rival-replica",
                LeaseDuration,
                TimeProvider.System
            );
            rivalTookOver.ShouldBeFalse();
        } finally {
            await drainer.StopAsync(CancellationToken.None);
        }
    }
}
