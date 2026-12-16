using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenFga.Sdk.Client;

namespace SealedFga.Fga.Outbox;

/// <summary>
///     Stamps every outbox row a save inserts with the authorization model id of this instance's
///     <see cref="OpenFgaClient" />, so the drainer — possibly another replica on another model
///     version — applies the row against the model its producer was built for.
///     <para>
///         <b>Ordering:</b> the generated <c>AddSealedFga</c> registers it after
///         <c>SealedFgaSaveChangesInterceptor</c>, whose rows it has to see. Rows added through the
///         <c>EnqueueFga*</c> extensions are already tracked by then. A row that already carries a model
///         id keeps it.
///     </para>
///     <para>
///         The <see cref="OpenFgaClient" /> is resolved only once a save actually inserts outbox rows, so
///         building a context never needs OpenFGA configuration (design-time <c>dotnet ef</c> included).
///     </para>
/// </summary>
/// <param name="serviceProvider">Resolves the <see cref="OpenFgaClient" /> whose configured model id is stamped.</param>
public class SealedFgaOutboxModelIdInterceptor(IServiceProvider serviceProvider) : SaveChangesInterceptor {
    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
        Stamp(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    ) {
        Stamp(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Stamp(DbContext? context) {
        if (context is null) {
            return;
        }

        string? modelId = null;
        foreach (var entry in context.ChangeTracker.Entries<SealedFgaOutboxEntry>()) {
            if (entry.State != EntityState.Added || entry.Entity.AuthorizationModelId is not null) {
                continue;
            }

            modelId ??= serviceProvider.GetRequiredService<OpenFgaClient>().AuthorizationModelId ?? string.Empty;
            if (modelId.Length == 0) {
                return;
            }

            entry.Entity.AuthorizationModelId = modelId;
        }
    }
}
