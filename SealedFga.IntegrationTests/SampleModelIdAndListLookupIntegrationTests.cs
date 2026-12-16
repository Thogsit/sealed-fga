using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SealedFga.Fga;
using SealedFga.Fga.Outbox;
using SealedFga.Sample;
using SealedFga.Sample.Database;
using SealedFga.Sample.Secret;
using Shouldly;
using Xunit;

namespace SealedFga.IntegrationTests;

/// <summary>
///     The model-id stamping and the list binder's relation lookup against the sample app's real
///     generated code and DI wiring, rather than the hand-written test doubles.
/// </summary>
[Collection(SampleWebAppCollection.Name)]
[Trait("Category", "Integration")]
public class SampleModelIdAndListLookupIntegrationTests(SampleWebAppFixture app) {
    [Fact]
    public async Task Annotated_entity_save_stamps_its_outbox_row_with_the_clients_model() {
        using var scope = app.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SealedFgaSampleContext>();
        var agency = new AgencyEntity { Name = "model-id-agency" };
        context.AgencyEntities.Add(agency);
        await context.SaveChangesAsync();
        var lastRowBefore = await context.Set<SealedFgaOutboxEntry>().MaxAsync(e => (long?) e.Id) ?? 0;

        context.SecretEntities.Add(new SecretEntity { Value = "model-id-secret", OwningAgencyId = agency.Id });
        await context.SaveChangesAsync();

        var rows = await context.Set<SealedFgaOutboxEntry>().Where(e => e.Id > lastRowBefore).ToListAsync();
        rows.ShouldNotBeEmpty();
        rows.ShouldAllBe(e => e.AuthorizationModelId == app.AuthorizationModelId);
    }

    [Fact]
    public void Relation_lookup_finds_the_generated_constant() {
        SealedFgaRelationLookup.Find(typeof(SecretEntityId), "can_view").ShouldBeSameAs(SecretEntityIdPermissions.can_view);
        SealedFgaRelationLookup.Find(typeof(SecretEntityId), "OwnedBy").ShouldBeSameAs(SecretEntityIdGroups.OwnedBy);
        SealedFgaRelationLookup.Find(typeof(SecretEntityId), "not_a_relation").ShouldBeNull();
    }

    [Fact]
    public async Task A_context_builds_and_saves_without_any_OpenFGA_configuration() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SealedFgaSampleContext>((sp, options) => {
                options.UseInMemoryDatabase(nameof(A_context_builds_and_saves_without_any_OpenFGA_configuration));
                options.AddSealedFga(sp);
            }
        );
        services.ConfigureSealedFga<SealedFgaSampleContext>(); // no ApiUrl: resolving the client throws
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var context = scope.ServiceProvider.GetRequiredService<SealedFgaSampleContext>();
        context.AgencyEntities.Add(new AgencyEntity { Name = "no-openfga" });

        await Should.NotThrowAsync(() => context.SaveChangesAsync());
    }
}
