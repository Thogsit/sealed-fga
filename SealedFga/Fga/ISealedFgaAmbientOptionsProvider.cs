using System.Threading;
using System.Threading.Tasks;
using SealedFga.AuthModel;

namespace SealedFga.Fga;

/// <summary>
///     Optional extensibility hook for the direct <see cref="ISealedFgaService" /> path: when an
///     implementation is registered in DI, <see cref="SealedFgaService" /> resolves it on every
///     operation that targets a <b>concrete object</b> and merges the returned per-call options
///     (contextual tuples, consistency) with any explicit per-call <see cref="SealedFgaQueryOptions" />.
///     Contextual tuples are unioned; an explicit per-call consistency wins over the ambient one.
///     <para>
///         This mirrors, for direct service calls, what <c>ISealedFgaBinderOptionsProvider</c> does for
///         the model binders. Typical use: injecting a request-scoped super-user contextual tuple derived
///         from the current principal, without threading a <c>queryOptions</c> argument through every
///         call site.
///     </para>
///     <para>
///         No registration keeps the service's default behavior with zero overhead (the provider is
///         never consulted). The library stays claims-agnostic: it passes only <c>(user, relation,
///         object)</c> and the implementation decides relevance.
///     </para>
///     <para>
///         <b>Lists:</b> <see cref="ISealedFgaService.ListObjectsAsync{TObjId}" />,
///         <see cref="ISealedFgaService.StreamListObjectsAsync{TObjId}" /> and the <c>[FgaAuthorizeList]</c>
///         binder (on its default <c>Normal</c> verdict) ask <see cref="GetListOptionsAsync{TObjId}" />
///         instead, since a list has no concrete object to key on. Its default returns <c>null</c>, so a
///         provider that only implements the check hook leaves lists unchanged.
///         <see cref="ISealedFgaService.ListUsersAsync{TObjId,TUserId}" /> consults neither hook.
///     </para>
/// </summary>
public interface ISealedFgaAmbientOptionsProvider {
    /// <summary>
    ///     Returns the per-call options (contextual tuples / consistency) to apply to one check-shaped
    ///     operation against a concrete object, or <c>null</c> for none. Called once per object — for a
    ///     batch check it is invoked per item with that item's object.
    /// </summary>
    /// <param name="user">The tuple's user/subject being checked.</param>
    /// <param name="relation">The relation being checked (bound to the object type).</param>
    /// <param name="objectId">The concrete object the operation targets.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <typeparam name="TObjId">The object ID type.</typeparam>
    ValueTask<SealedFgaQueryOptions?> GetCheckOptionsAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        TObjId objectId,
        CancellationToken cancellationToken = default
    ) where TObjId : ISealedFgaTypeId<TObjId>;

    /// <summary>
    ///     Returns the per-call options (contextual tuples / consistency) to apply to one list-shaped
    ///     operation — <c>ListObjects</c>, its streamed variant, or the list binder — or <c>null</c> for
    ///     none. Merged exactly like the check options: contextual tuples are unioned with the per-call
    ///     ones, an explicit per-call consistency wins.
    /// </summary>
    /// <param name="user">The subject whose objects are listed.</param>
    /// <param name="relation">The relation being listed (bound to the object type).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <typeparam name="TObjId">The listed object ID type.</typeparam>
    ValueTask<SealedFgaQueryOptions?> GetListOptionsAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        CancellationToken cancellationToken = default
    ) where TObjId : ISealedFgaTypeId<TObjId>
        => ValueTask.FromResult<SealedFgaQueryOptions?>(null);
}
