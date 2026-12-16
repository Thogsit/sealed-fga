using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenFga.Sdk.Client;
using OpenFga.Sdk.Client.Model;
using OpenFga.Sdk.Model;
using SealedFga.AuthModel;
using SealedFga.Exceptions;
using SealedFga.Util;
using Tuple = OpenFga.Sdk.Model.Tuple;

namespace SealedFga.Fga;

/// <summary>
///     Wrapper class for communicating with the OpenFGA service using strongly typed IDs.
///     Handles reads directly; queues writes/deletes for reliable processing.
/// </summary>
/// <param name="openFgaClient">The configured OpenFGA client.</param>
/// <param name="options">The SealedFGA options.</param>
/// <param name="modelCache">
///     The shared authorization-model cache (DI registers a singleton). <c>null</c> — e.g. direct
///     construction in tests — falls back to a private per-instance cache, which for a scoped
///     service means effectively no cross-request caching.
/// </param>
/// <param name="ambientOptionsProvider">
///     Optional ambient options provider (see <see cref="ISealedFgaAmbientOptionsProvider" />).
///     <c>null</c> (the default, and what the DI container injects when nothing is registered) keeps
///     the service's behavior byte-identical to a pure per-call-options service — the provider is
///     never consulted. When present, it is resolved on every concrete-object operation and its
///     options are merged into the effective per-call options.
/// </param>
/// <param name="logger">Optional logger; <c>null</c> disables the service's warnings.</param>
public class SealedFgaService(
    OpenFgaClient openFgaClient,
    IOptions<SealedFgaOptions> options,
    SealedFgaAuthModelCache? modelCache = null,
    ISealedFgaAmbientOptionsProvider? ambientOptionsProvider = null,
    ILogger<SealedFgaService>? logger = null
) : ISealedFgaService {
    private readonly ILogger _logger = logger ?? NullLogger<SealedFgaService>.Instance;

    private readonly SealedFgaAuthModelCache _modelCache = modelCache ?? new SealedFgaAuthModelCache();

    private int MaxTuplesPerWrite => Math.Max(1, options.Value.MaxTuplesPerWrite);

    private int MaxChecksPerBatchCheck => Math.Max(1, options.Value.MaxChecksPerBatchCheck);

    private int MaxParallelBatchCheckRequests => Math.Max(1, options.Value.MaxParallelBatchCheckRequests);

    /// <summary>
    ///     Resolves the effective read consistency for a <b>list-shaped</b> operation: the per-call
    ///     value wins, falling back to <see cref="SealedFgaOptions.DefaultListConsistency" />. Single
    ///     <c>Check</c>/<c>BatchCheck</c> calls deliberately do not use this.
    /// </summary>
    private ConsistencyPreference? ResolveListConsistency(SealedFgaQueryOptions? queryOptions)
        => queryOptions?.Consistency ?? options.Value.DefaultListConsistency;


    #region Strongly-Typed ID Methods

    /// <inheritdoc />
    public Task DeleteObjectFromOpenFgaIncludingAllRelations<TObjId>(TObjId objId)
        where TObjId : ISealedFgaTypeId<TObjId>
        => DeleteAllRelationsForRawObjectAsync(
            objId.AsOpenFgaIdTupleString(),
            IdUtil.GetNameByIdType(typeof(TObjId))
        );

    /// <inheritdoc />
    public async Task DeleteAllRelationsForRawObjectAsync(
        string rawObjectId,
        string typeName,
        CancellationToken cancellationToken = new()
    ) {
        // Stored tuples where the object appears as the object ...
        var relationTuples = await ListAllRelationsToObjectAsync(rawObjectId, cancellationToken);
        // ... and stored tuples where it appears as the user/subject.
        relationTuples.AddRange(
            await ListAllRelationsFromUserAsync(rawObjectId, typeName, cancellationToken)
        );

        // Nuke all relations from and to the object; effectively deleting it from OpenFGA.
        // DistinctTuples matters: ignore semantics only cover store-level conflicts, the server
        // still rejects duplicate tuples within a single request.
        await DeleteTuplesAsync(DistinctTuples(relationTuples), cancellationToken);
    }


    /// <inheritdoc />
    public async Task EnsureCheckAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        TObjId objectId,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        if (!await CheckAsync(user, relation, objectId, queryOptions, cancellationToken)) {
            throw new FgaForbiddenException(user, relation, objectId);
        }
    }

    /// <inheritdoc />
    public async Task<bool> CheckAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        TObjId objectId,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        var effectiveOptions =
            await ResolveEffectiveOptionsAsync(user, relation, objectId, queryOptions, cancellationToken);
        return await CheckAsync(new TupleKey {
                User = user.AsOpenFgaIdTupleString(),
                Relation = relation.AsOpenFgaString(),
                Object = objectId.AsOpenFgaIdTupleString(),
            },
            effectiveOptions,
            cancellationToken
        );
    }

    /// <summary>
    ///     Merges any ambient options (from <see cref="ISealedFgaAmbientOptionsProvider" />) for one
    ///     concrete-object operation into the explicit per-call options. Fast path: when no provider is
    ///     registered, returns <paramref name="queryOptions" /> unchanged with zero extra work.
    /// </summary>
    private async ValueTask<SealedFgaQueryOptions?> ResolveEffectiveOptionsAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        TObjId objectId,
        SealedFgaQueryOptions? queryOptions,
        CancellationToken cancellationToken
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        if (ambientOptionsProvider is null) {
            return queryOptions;
        }

        var ambient = await ambientOptionsProvider.GetCheckOptionsAsync(
            user,
            relation,
            objectId,
            cancellationToken
        );
        return SealedFgaQueryOptions.Merge(ambient, queryOptions);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<TObjId>> ListObjectsAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        var effectiveOptions = await ResolveEffectiveListOptionsAsync(user, relation, queryOptions, cancellationToken);
        var objectStrings = await ListObjectsAsync(
            user.AsOpenFgaIdTupleString(),
            relation.AsOpenFgaString(),
            IdUtil.GetNameByIdType(typeof(TObjId)),
            effectiveOptions,
            cancellationToken
        );

        return objectStrings.Select(ParseObjectString<TObjId>);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TObjId> StreamListObjectsAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        SealedFgaQueryOptions? queryOptions = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(relation);

        var effectiveOptions = await ResolveEffectiveListOptionsAsync(user, relation, queryOptions, cancellationToken);
        var consistency = ResolveListConsistency(effectiveOptions);
        var stream = openFgaClient.StreamedListObjects(
            new ClientListObjectsRequest {
                User = user.AsOpenFgaIdTupleString(),
                Relation = relation.AsOpenFgaString(),
                Type = IdUtil.GetNameByIdType(typeof(TObjId)),
                ContextualTuples = effectiveOptions?.ToClientTupleKeys(),
            },
            consistency is null ? null : new ClientListObjectsOptions { Consistency = consistency },
            cancellationToken
        );

        await foreach (var item in stream.WithCancellation(cancellationToken)) {
            yield return ParseObjectString<TObjId>(item.Object);
        }
    }

    /// <summary>
    ///     Merges any ambient list options (<see cref="ISealedFgaAmbientOptionsProvider.GetListOptionsAsync{TObjId}" />)
    ///     into the explicit per-call options. Returns <paramref name="queryOptions" /> unchanged when no
    ///     provider is registered.
    /// </summary>
    private async ValueTask<SealedFgaQueryOptions?> ResolveEffectiveListOptionsAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        SealedFgaQueryOptions? queryOptions,
        CancellationToken cancellationToken
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        if (ambientOptionsProvider is null) {
            return queryOptions;
        }

        var ambient = await ambientOptionsProvider.GetListOptionsAsync(user, relation, cancellationToken);
        return SealedFgaQueryOptions.Merge(ambient, queryOptions);
    }

    /// <summary>
    ///     The raw-string counterpart of <see cref="ResolveEffectiveListOptionsAsync{TObjId}" /> for the
    ///     list binder, which only knows the ID type at run time. The provider receives the generated
    ///     relation constant and, when the subject is a plain <c>type:id</c> of a registered ID type, the
    ///     strongly typed ID — the same values a typed call would pass. A relation the ID type's
    ///     generated classes do not declare skips the provider, as no typed caller could ask for it.
    /// </summary>
    internal ValueTask<SealedFgaQueryOptions?> ResolveEffectiveListOptionsAsync(
        Type objectIdType,
        string rawUser,
        string rawRelation,
        SealedFgaQueryOptions? queryOptions,
        CancellationToken cancellationToken
    ) {
        if (ambientOptionsProvider is null) {
            return ValueTask.FromResult(queryOptions);
        }

        var relation = SealedFgaRelationLookup.Find(objectIdType, rawRelation);
        if (relation is null) {
            return ValueTask.FromResult(queryOptions);
        }

        return (ValueTask<SealedFgaQueryOptions?>) ResolveUntypedListOptionsMethod
                                                  .MakeGenericMethod(objectIdType)
                                                  .Invoke(this, [SealedFgaRawUser.From(rawUser), relation, queryOptions, cancellationToken])!;
    }

    private static readonly MethodInfo ResolveUntypedListOptionsMethod =
        typeof(SealedFgaService).GetMethod(
            nameof(ResolveUntypedListOptionsAsync),
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;

    /// <summary>Reflection target for the raw overload: casts the relation back to its typed form.</summary>
    private ValueTask<SealedFgaQueryOptions?> ResolveUntypedListOptionsAsync<TObjId>(
        ISealedFgaUser user,
        object relation,
        SealedFgaQueryOptions? queryOptions,
        CancellationToken cancellationToken
    )
        where TObjId : ISealedFgaTypeId<TObjId>
        => ResolveEffectiveListOptionsAsync(user, (ISealedFgaRelation<TObjId>) relation, queryOptions, cancellationToken);

    /// <summary>Parses an OpenFGA <c>type:id</c> object string into the strongly typed ID.</summary>
    private static TObjId ParseObjectString<TObjId>(string objectString) where TObjId : notnull {
        var separatorIndex = objectString.IndexOf(':');
        var rawId = separatorIndex >= 0 ? objectString[(separatorIndex + 1)..] : objectString;
        return IdUtil.ParseId<TObjId>(rawId);
    }

    /// <inheritdoc />
    public async Task<SealedFgaListUsersResult<TUserId>> ListUsersAsync<TObjId, TUserId>(
        TObjId objectId,
        ISealedFgaRelation<TObjId> relation,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId>
        where TUserId : ISealedFgaTypeId<TUserId> {
        ArgumentNullException.ThrowIfNull(relation);
        ArgumentNullException.ThrowIfNull(objectId);

        var userTypeName = IdUtil.GetNameByIdType(typeof(TUserId));
        var users = await ListUsersAsync(
            new FgaObject {
                Type = IdUtil.GetNameByIdType(typeof(TObjId)),
                Id = objectId.ToString(),
            },
            relation.AsOpenFgaString(),
            [new UserTypeFilter { Type = userTypeName }],
            queryOptions,
            cancellationToken
        );

        return MapListUsersResult<TUserId>(users);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ISealedFgaRelation<TObjId>>> ListRelationsAsync<TObjId>(
        ISealedFgaUser user,
        IEnumerable<ISealedFgaRelation<TObjId>> relations,
        TObjId objectId,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(objectId);

        var relationList = relations.ToList();
        if (relationList.Count == 0) {
            return [];
        }

        var rawUser = user.AsOpenFgaIdTupleString();
        var rawObject = objectId.AsOpenFgaIdTupleString();
        var tupleKeys = relationList.Select(relation => new TupleKey {
                User = rawUser,
                Relation = relation.AsOpenFgaString(),
                Object = rawObject,
            }
        ).ToList();

        // The ambient provider is asked per relation, exactly as CheckAsync would ask it: a provider
        // may grant contextual tuples for one relation and withhold them for another, and sharing
        // one relation's answer would make the result depend on the order of the candidates.
        // A batch carries a single consistency, which grants nothing, so the first relation's
        // resolved value stands in for all of them.
        var contextualTuples = new ContextualTupleKeys?[relationList.Count];
        SealedFgaQueryOptions? consistencySource = null;
        for (var i = 0; i < relationList.Count; i++) {
            var effectiveOptions = await ResolveEffectiveOptionsAsync(
                user,
                relationList[i],
                objectId,
                queryOptions,
                cancellationToken
            );
            contextualTuples[i] = effectiveOptions?.ToContextualTupleKeys();
            if (i == 0) {
                consistencySource = effectiveOptions;
            }
        }

        var results = (await BatchCheckCoreAsync(
            tupleKeys,
            index => contextualTuples[index],
            ResolveListConsistency(consistencySource),
            cancellationToken
        )).ToList();

        return relationList.Where((_, index) => results[index]).ToList();
    }

    /// <inheritdoc />
    public async Task<Dictionary<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object), bool>>
        BatchCheckAsync<TObjId>(
            IEnumerable<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object)> checks,
            SealedFgaQueryOptions? queryOptions = null,
            CancellationToken cancellationToken = new()
        )
        where TObjId : ISealedFgaTypeId<TObjId> {
        var checksAsList = checks.ToList();

        // Fast path: no ambient provider → one shared tuple set, allocation-free, byte-identical to before.
        if (ambientOptionsProvider is null) {
            var contextualTuples = queryOptions?.ToContextualTupleKeys();
            var fastResults = (await BatchCheckCoreAsync(
                ToBatchTupleKeys(checksAsList),
                _ => contextualTuples,
                queryOptions?.Consistency,
                cancellationToken
            )).ToList();

            return MapResultsByCheck(checksAsList, fastResults);
        }

        // With a provider, resolve ambient options per item (each item has its own object) and union
        // them into that item's contextual tuples. Batch consistency stays the explicit per-call value:
        // a batch carries a single whole-request consistency, so a per-item ambient one cannot apply.
        var perItemTuples = await ResolveAmbientBatchTuplesAsync(
            checksAsList,
            _ => queryOptions?.ContextualTuples,
            cancellationToken
        );
        var results = (await BatchCheckCoreAsync(
            ToBatchTupleKeys(checksAsList),
            index => perItemTuples[index],
            queryOptions?.Consistency,
            cancellationToken
        )).ToList();

        return MapResultsByCheck(checksAsList, results);
    }

    /// <inheritdoc />
    public async Task<Dictionary<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object), bool>>
        BatchCheckAsync<TObjId>(
            IEnumerable<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object)> checks,
            Func<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object),
                IReadOnlyCollection<SealedFgaContextualTuple>?> contextualTuplesFactory,
            ConsistencyPreference? consistency = null,
            CancellationToken cancellationToken = new()
        )
        where TObjId : ISealedFgaTypeId<TObjId> {
        ArgumentNullException.ThrowIfNull(contextualTuplesFactory);

        var checksAsList = checks.ToList();

        // Fast path: no ambient provider → the factory's per-item tuples are used verbatim.
        if (ambientOptionsProvider is null) {
            var fastResults = (await BatchCheckCoreAsync(
                ToBatchTupleKeys(checksAsList),
                index => SealedFgaContextualTuple.ToContextualTupleKeys(contextualTuplesFactory(checksAsList[index])),
                consistency,
                cancellationToken
            )).ToList();

            return MapResultsByCheck(checksAsList, fastResults);
        }

        // With a provider, union the ambient per-item tuples with the factory's per-item tuples.
        var perItemTuples = await ResolveAmbientBatchTuplesAsync(
            checksAsList,
            check => contextualTuplesFactory(check),
            cancellationToken
        );
        var results = (await BatchCheckCoreAsync(
            ToBatchTupleKeys(checksAsList),
            index => perItemTuples[index],
            consistency,
            cancellationToken
        )).ToList();

        return MapResultsByCheck(checksAsList, results);
    }

    /// <summary>
    ///     Resolves the ambient provider once per batch item and unions its contextual tuples with the
    ///     item's own tuples (from <paramref name="perItemTuples" />), returning the ready-to-send SDK
    ///     shape per index. Only called when <see cref="ambientOptionsProvider" /> is non-null.
    /// </summary>
    private async Task<ContextualTupleKeys?[]> ResolveAmbientBatchTuplesAsync<TObjId>(
        List<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object)> checks,
        Func<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object),
            IReadOnlyCollection<SealedFgaContextualTuple>?> perItemTuples,
        CancellationToken cancellationToken
    )
        where TObjId : ISealedFgaTypeId<TObjId> {
        var resolved = new ContextualTupleKeys?[checks.Count];
        for (var i = 0; i < checks.Count; i++) {
            var check = checks[i];
            var ambient = await ambientOptionsProvider!.GetCheckOptionsAsync(
                check.User,
                check.Relation,
                check.Object,
                cancellationToken
            );
            var merged = UnionContextualTuples(ambient?.ContextualTuples, perItemTuples(check));
            resolved[i] = SealedFgaContextualTuple.ToContextualTupleKeys(merged);
        }

        return resolved;
    }

    /// <summary>Unions two contextual-tuple sets, treating null/empty as "nothing"; returns null when both are empty.</summary>
    private static IReadOnlyCollection<SealedFgaContextualTuple>? UnionContextualTuples(
        IReadOnlyCollection<SealedFgaContextualTuple>? first,
        IReadOnlyCollection<SealedFgaContextualTuple>? second
    ) {
        if (first is not { Count: > 0 }) {
            return second;
        }

        if (second is not { Count: > 0 }) {
            return first;
        }

        return first.Concat(second).ToList();
    }

    /// <summary>Projects typed checks to raw batch tuple keys, preserving order.</summary>
    private static List<TupleKey> ToBatchTupleKeys<TObjId>(
        List<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object)> checks
    )
        where TObjId : ISealedFgaTypeId<TObjId>
        => checks.Select(check => new TupleKey {
                User = check.User.AsOpenFgaIdTupleString(),
                Relation = check.Relation.AsOpenFgaString(),
                Object = check.Object.AsOpenFgaIdTupleString(),
            }
        ).ToList();

    /// <summary>
    ///     Maps positional batch results back to their checks. Uses the indexer (not IndexOf) so
    ///     duplicate checks collapse to a single entry instead of throwing or mis-mapping.
    /// </summary>
    private static Dictionary<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object), bool>
        MapResultsByCheck<TObjId>(
            List<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object)> checks,
            List<bool> results
        )
        where TObjId : ISealedFgaTypeId<TObjId> {
        var resultsByCheck =
            new Dictionary<(ISealedFgaUser User, ISealedFgaRelation<TObjId> Relation, TObjId Object), bool>();
        for (var i = 0; i < checks.Count; i++) {
            var check = checks[i];
            resultsByCheck[(check.User, check.Relation, check.Object)] = results[i];
        }

        return resultsByCheck;
    }

    /// <summary>Maps an OpenFGA <c>ListUsers</c> response to the typed, wildcard-aware result.</summary>
    internal static SealedFgaListUsersResult<TUserId> MapListUsersResult<TUserId>(IEnumerable<User> users)
        where TUserId : ISealedFgaTypeId<TUserId> {
        var concrete = new List<TUserId>();
        var usersets = new List<SealedFgaListUsersUserset<TUserId>>();
        var hasWildcard = false;

        foreach (var user in users) {
            if (user.Object is not null) {
                concrete.Add(IdUtil.ParseId<TUserId>(user.Object.Id));
            } else if (user.Userset is not null) {
                usersets.Add(new SealedFgaListUsersUserset<TUserId>(
                    IdUtil.ParseId<TUserId>(user.Userset.Id),
                    user.Userset.Relation
                ));
            } else if (user.Wildcard is not null) {
                hasWildcard = true;
            }
        }

        return new SealedFgaListUsersResult<TUserId>(concrete, usersets, hasWildcard);
    }

    #endregion

    #region Raw String Methods

    /// <summary>
    ///     Reads tuples from OpenFGA directly using raw strings (not queued).
    /// </summary>
    /// <param name="rawUser">Optional user filter</param>
    /// <param name="rawRelation">Optional relation filter</param>
    /// <param name="rawObject">Optional object filter</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of tuples matching the criteria</returns>
    internal async Task<IEnumerable<Tuple>> ReadAsync(
        string? rawUser = null,
        string? rawRelation = null,
        string? rawObject = null,
        CancellationToken cancellationToken = new()
    ) {
        var request = new ClientReadRequest {
            User = rawUser,
            Relation = rawRelation,
            Object = rawObject,
        };

        // Follow the continuation token so callers see every stored tuple, not just the first page.
        return await ReadAllPagesAsync(request, cancellationToken);
    }

    /// <summary>
    ///     Checks authorization using raw strings.
    /// </summary>
    /// <param name="tuple">The tuple to check</param>
    /// <param name="queryOptions">Optional per-call options (contextual tuples, consistency)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if the relation exists, false otherwise</returns>
    internal async Task<bool> CheckAsync(
        TupleKey tuple,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    ) {
        var response = await openFgaClient.Check(new ClientCheckRequest {
                User = tuple.User,
                Relation = tuple.Relation,
                Object = tuple.Object,
                ContextualTuples = queryOptions?.ToClientTupleKeys(),
            },
            queryOptions is null ? null : new ClientCheckOptions { Consistency = queryOptions.Consistency },
            cancellationToken
        );

        return response.Allowed ?? false;
    }

    /// <summary>
    ///     Lists objects that a user has a specific relation to using raw strings.
    /// </summary>
    /// <param name="rawUser">The user string</param>
    /// <param name="rawRelation">The relation string</param>
    /// <param name="objectTypeName">The type of objects to list</param>
    /// <param name="queryOptions">Optional per-call options (contextual tuples, consistency)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of object strings</returns>
    internal async Task<IEnumerable<string>> ListObjectsAsync(
        string rawUser,
        string rawRelation,
        string objectTypeName,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    ) {
        var consistency = ResolveListConsistency(queryOptions);
        var response = await openFgaClient.ListObjects(new ClientListObjectsRequest {
                User = rawUser,
                Relation = rawRelation,
                Type = objectTypeName,
                ContextualTuples = queryOptions?.ToClientTupleKeys(),
            },
            consistency is null ? null : new ClientListObjectsOptions { Consistency = consistency },
            cancellationToken
        );

        var maxResults = options.Value.ListObjectsMaxResults;
        if (maxResults > 0 && response.Objects.Count == maxResults) {
            _logger.LogWarning(
                "ListObjects for {User} {Relation} on type {ObjectType} returned exactly {Count} objects, the "
                + "configured ListObjectsMaxResults. OpenFGA truncates silently at its cap, so the result is "
                + "probably incomplete; use StreamListObjectsAsync for unbounded lists.",
                rawUser,
                rawRelation,
                objectTypeName,
                maxResults
            );
        }

        return response.Objects;
    }

    /// <summary>
    ///     Lists the subjects related to an object using raw request parts. Single-shot (no
    ///     continuation token in the SDK response); honors <see cref="SealedFgaOptions.DefaultListConsistency" />.
    /// </summary>
    /// <param name="fgaObject">The object whose subjects are listed.</param>
    /// <param name="rawRelation">The relation string.</param>
    /// <param name="userFilters">The user-type filters constraining which subject types are returned.</param>
    /// <param name="queryOptions">Optional per-call options (contextual tuples, consistency).</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The raw OpenFGA users from the response (empty when none).</returns>
    internal async Task<List<User>> ListUsersAsync(
        FgaObject fgaObject,
        string rawRelation,
        List<UserTypeFilter> userFilters,
        SealedFgaQueryOptions? queryOptions = null,
        CancellationToken cancellationToken = new()
    ) {
        var consistency = ResolveListConsistency(queryOptions);
        var response = await openFgaClient.ListUsers(new ClientListUsersRequest {
                Object = fgaObject,
                Relation = rawRelation,
                UserFilters = userFilters,
                ContextualTuples = queryOptions?.ToClientTupleKeys(),
            },
            consistency is null ? null : new ClientListUsersOptions { Consistency = consistency },
            cancellationToken
        );

        return response.Users ?? [];
    }

    /// <summary>
    ///     Retrieves all relations associated with a specific object.
    /// </summary>
    /// <param name="rawObject">The ID of the object for which relations are to be listed.</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation if needed.</param>
    /// <returns>
    ///     An asynchronous task containing a collection of tuples representing relations tied to the specified object.
    /// </returns>
    internal async Task<List<TupleKey>> ListAllRelationsToObjectAsync(
        string rawObject,
        CancellationToken cancellationToken = new()
    ) {
        var readRequest = new ClientReadRequest {
            Object = rawObject,
        };

        var tuples = await ReadAllPagesAsync(readRequest, cancellationToken);
        return tuples.Select(t => t.Key).ToList();
    }

    /// <summary>
    ///     Retrieves all relation tuples where the specified user is related to other objects within the FGA system.
    /// </summary>
    /// <param name="rawUser">The ID of the user for whom relations are to be retrieved</param>
    /// <param name="userTypeName">The type name of the user</param>
    /// <param name="cancellationToken">Cancellation token to observe while waiting for the task to complete</param>
    /// <returns>A task that represents the asynchronous operation, containing a list of relation tuples</returns>
    internal async Task<List<TupleKey>> ListAllRelationsFromUserAsync(
        string rawUser,
        string userTypeName,
        CancellationToken cancellationToken = new()
    ) {
        // Determine which object types can reference our type as a directly related user. The
        // model is served from the shared cache (indefinite when the client pins a model ID,
        // TTL-bounded otherwise) instead of a fresh server read per call.
        var authModel = await _modelCache.GetModelAsync(
            openFgaClient.AuthorizationModelId,
            options.Value.AuthorizationModelCacheTtl,
            async () => {
                var response = await openFgaClient.ReadAuthorizationModel(cancellationToken: cancellationToken);
                return response.AuthorizationModel!;
            }
        );
        var typeDefinitions = authModel.TypeDefinitions;

        var relationTuples = new List<TupleKey>();
        foreach (var typeDef in typeDefinitions) {
            var referencesToOurType = typeDef.Metadata?.Relations?.Values
                                             .SelectMany(rel => rel.DirectlyRelatedUserTypes ?? [])
                                             .Where(rt => rt.Type == userTypeName)
                                             .ToList()
                                      ?? [];
            if (referencesToOurType.Count == 0) {
                continue;
            }

            // OpenFGA's Read matches the user exactly, so the object as a plain subject
            // ("agency:1") and as each userset subject the model allows ("agency:1#Member") are
            // separate reads. Missing the usersets would leave their grants stored after the purge.
            var subjects = referencesToOurType
                          .Select(rt => rt.Relation)
                          .Where(relation => !string.IsNullOrEmpty(relation))
                          .Distinct()
                          .Select(relation => $"{rawUser}#{relation}")
                          .Prepend(rawUser);

            foreach (var subject in subjects) {
                // Read STORED tuples where our object is the user on any object of this type. Using
                // Read (not ListObjects) ensures we only get physically stored tuples, never computed
                // ones that could not actually be deleted.
                var tuples = await ReadAllPagesAsync(
                    new ClientReadRequest {
                        User = subject,
                        Object = $"{typeDef.Type}:",
                    },
                    cancellationToken
                );
                relationTuples.AddRange(tuples.Select(t => t.Key));
            }
        }

        return relationTuples;
    }

    /// <summary>
    ///     The core batch-check path (raw strings). Contextual tuples are resolved <b>per item</b> via
    ///     <paramref name="contextualTuplesByIndex" /> — this is what makes both a single shared tuple
    ///     set and per-object tuple sets expressible over the same request.
    /// </summary>
    /// <param name="checks">Check requests, in the order results are mapped back to.</param>
    /// <param name="contextualTuplesByIndex">
    ///     Returns the contextual tuples for the check at the given index (or <c>null</c> for none).
    /// </param>
    /// <param name="consistency">Optional read consistency applied to the whole batch.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Results in the same order as input checks</returns>
    internal async Task<IEnumerable<bool>> BatchCheckCoreAsync(
        IReadOnlyList<TupleKey> checks,
        Func<int, ContextualTupleKeys?> contextualTuplesByIndex,
        ConsistencyPreference? consistency,
        CancellationToken cancellationToken
    ) {
        if (checks.Count == 0) {
            return [];
        }

        // Native server-side batch check. Each item carries its ordinal index as a correlation ID
        // (matching OpenFGA's ^[\w\d-]{1,36}$ constraint) so results — which may come back in any
        // order — map deterministically back to the input order.
        //
        // The SDK chunks and parallelizes for us, but its defaults (50 per request, 10 requests in
        // flight) let one call ask OpenFGA to resolve 500 checks at once, which exhausts the server's
        // datastore connection pool and wedges it irrecoverably — see MaxChecksPerBatchCheck. Both
        // bounds are passed explicitly: capping request size alone does not help, because parallel
        // small requests reach the same total concurrency.
        var request = new ClientBatchCheckRequest {
            Checks = checks.Select((check, index) => new ClientBatchCheckItem {
                    User = check.User,
                    Relation = check.Relation,
                    Object = check.Object,
                    ContextualTuples = contextualTuplesByIndex(index),
                    CorrelationId = index.ToString(CultureInfo.InvariantCulture),
                }
            ).ToList(),
        };

        var response = await openFgaClient.BatchCheck(
            request,
            new ClientBatchCheckOptions {
                Consistency = consistency,
                MaxBatchSize = MaxChecksPerBatchCheck,
                MaxParallelRequests = MaxParallelBatchCheckRequests,
            },
            cancellationToken
        );

        return MapBatchCheckResults(response.Result, checks.Count);
    }

    /// <summary>
    ///     Maps a batch-check response back to the input order via the ordinal correlation IDs.
    ///     The response must be complete and well-formed: a per-item error, a missing, duplicate,
    ///     or unparseable correlation ID must NOT be silently read as "not allowed" — that would
    ///     let a transient failure masquerade as "tuple does not exist" and corrupt callers that
    ///     act on the results. Any such response throws <see cref="FgaBatchCheckException" /> so
    ///     the operation can be retried.
    /// </summary>
    internal static bool[] MapBatchCheckResults(
        IEnumerable<ClientBatchCheckSingleResponse> responseItems,
        int requestCount
    ) {
        var results = new bool[requestCount];
        var covered = new bool[requestCount];
        foreach (var single in responseItems) {
            if (single.Error != null) {
                throw new FgaBatchCheckException(single.Request, single.Error);
            }

            if (!int.TryParse(
                    single.CorrelationId,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var index
                )
                || index < 0
                || index >= requestCount) {
                throw new FgaBatchCheckException(
                    $"Batch check response contains an unknown correlation ID '{single.CorrelationId}' "
                    + $"(expected 0..{requestCount - 1})."
                );
            }

            if (covered[index]) {
                throw new FgaBatchCheckException(
                    $"Batch check response contains a duplicate correlation ID '{single.CorrelationId}'."
                );
            }

            covered[index] = true;
            results[index] = single.Allowed;
        }

        var missing = new List<string>();
        for (var i = 0; i < requestCount; i++) {
            if (!covered[i]) {
                missing.Add(i.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (missing.Count > 0) {
            throw new FgaBatchCheckException(
                $"Batch check response is incomplete: no result for correlation ID(s) {string.Join(", ", missing)}."
            );
        }

        return results;
    }

    #endregion

    #region Write/Delete Methods

    /// <inheritdoc />
    public Task WriteAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        TObjId objectId,
        CancellationToken ct = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId>
        => WriteAsync([SealedFgaTupleOperation.Of(user, relation, objectId)], ct);

    /// <inheritdoc />
    public Task DeleteAsync<TObjId>(
        ISealedFgaUser user,
        ISealedFgaRelation<TObjId> relation,
        TObjId objectId,
        CancellationToken ct = new()
    )
        where TObjId : ISealedFgaTypeId<TObjId>
        => DeleteAsync([SealedFgaTupleOperation.Of(user, relation, objectId)], ct);

    /// <inheritdoc />
    public Task WriteAsync(IReadOnlyCollection<SealedFgaTupleOperation> writes, CancellationToken ct = new())
        => ApplyTuplesAsync(ToTupleKeys(writes), [], ct);

    /// <inheritdoc />
    public Task DeleteAsync(IReadOnlyCollection<SealedFgaTupleOperation> deletes, CancellationToken ct = new())
        => ApplyTuplesAsync([], ToTupleKeys(deletes), ct);

    /// <inheritdoc />
    public Task ApplyAsync(
        IReadOnlyCollection<SealedFgaTupleOperation> writes,
        IReadOnlyCollection<SealedFgaTupleOperation> deletes,
        CancellationToken ct = new()
    )
        => ApplyTuplesAsync(ToTupleKeys(writes), ToTupleKeys(deletes), ct);

    /// <summary>
    ///     Writes a list of raw tuples to OpenFGA. Idempotent server-side: tuples that already exist
    ///     are ignored (<c>OnDuplicateWrites = Ignore</c>) rather than failing the request, and —
    ///     unlike a check-then-write — a stored tuple is <b>always</b> materialized even when a
    ///     computed relation (e.g. a union arm) already grants the same access.
    ///     <para>
    ///         Internal: consumers build tuples via the typed <see cref="WriteAsync{TObjId}" /> /
    ///         <see cref="WriteAsync(IReadOnlyCollection{SealedFgaTupleOperation},CancellationToken)" />
    ///         overloads instead of raw <see cref="TupleKey" />s.
    ///     </para>
    /// </summary>
    /// <param name="tuples">The list of tuples to write</param>
    /// <param name="ct">The cancellation token to cancel the operation if needed</param>
    internal Task WriteTuplesAsync(
        List<TupleKey> tuples,
        CancellationToken ct = new()
    )
        => ApplyTuplesAsync(tuples, [], ct);

    /// <summary>
    ///     Deletes a list of raw tuples from OpenFGA. Idempotent server-side: tuples that are not
    ///     stored are ignored (<c>OnMissingDeletes = Ignore</c>) rather than failing the request,
    ///     so deleting a never-stored tuple is a no-op.
    ///     <para>
    ///         Internal: consumers build tuples via the typed <see cref="DeleteAsync{TObjId}" /> /
    ///         <see cref="DeleteAsync(IReadOnlyCollection{SealedFgaTupleOperation},CancellationToken)" />
    ///         overloads instead of raw <see cref="TupleKey" />s.
    ///     </para>
    /// </summary>
    /// <param name="tuples">The list of tuples to delete</param>
    /// <param name="ct">The cancellation token to cancel the operation if needed</param>
    internal Task DeleteTuplesAsync(List<TupleKey> tuples, CancellationToken ct = new())
        => ApplyTuplesAsync([], tuples, ct);

    /// <summary>
    ///     Applies writes and deletes in one OpenFGA request, converting any non-empty failure list
    ///     into an <see cref="FgaWriteException" /> — the shared throwing wrapper behind every public
    ///     write/delete overload and the internal raw path.
    /// </summary>
    private async Task ApplyTuplesAsync(List<TupleKey> writeTuples, List<TupleKey> deleteTuples, CancellationToken ct) {
        var failures = await WriteAndDeleteTuplesWithOutcomesAsync(writeTuples, deleteTuples, ct);
        if (failures.Count > 0) {
            throw new FgaWriteException(failures);
        }
    }

    /// <summary>Projects typed tuple operations to raw <see cref="TupleKey" />s, rejecting default-constructed entries.</summary>
    private static List<TupleKey> ToTupleKeys(IReadOnlyCollection<SealedFgaTupleOperation> operations) {
        ArgumentNullException.ThrowIfNull(operations);
        return operations.Select(op => op.ToTupleKey()).ToList();
    }

    /// <summary>
    ///     Applies writes and deletes as a <b>non-transactional</b> OpenFGA write: the SDK splits
    ///     the operations into chunks of <see cref="MaxTuplesPerWrite" /> (OpenFGA rejects a single
    ///     request above its per-write limit, default 100) and applies them as independent
    ///     requests, so a large operation is not atomic across chunks — safe here because ignore
    ///     semantics make the operations idempotent and re-runnable by the outbox drainer.
    ///     In this mode the SDK reports failures per tuple instead of throwing; the failed items
    ///     are returned so callers can attribute failures to individual tuples — the public
    ///     write/delete methods convert a non-empty failure list into an
    ///     <see cref="FgaWriteException" />, while the outbox drainer maps failures back to the
    ///     originating rows for per-row retry bookkeeping.
    /// </summary>
    /// <returns>The failed response items; empty when every tuple was applied.</returns>
    /// <param name="writeTuples">The tuples to write.</param>
    /// <param name="deleteTuples">The tuples to delete.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="authorizationModelId">
    ///     The model to validate the tuples against; <c>null</c> uses the client's configured model.
    /// </param>
    internal async Task<List<ClientWriteSingleResponse>> WriteAndDeleteTuplesWithOutcomesAsync(
        List<TupleKey> writeTuples,
        List<TupleKey> deleteTuples,
        CancellationToken ct,
        string? authorizationModelId = null
    ) {
        if (writeTuples.Count == 0 && deleteTuples.Count == 0) {
            return [];
        }

        var response = await openFgaClient.Write(
            new ClientWriteRequest {
                Writes = writeTuples.Select(tuple => new ClientTupleKey {
                        User = tuple.User,
                        Relation = tuple.Relation,
                        Object = tuple.Object,
                    }
                ).ToList(),
                Deletes = deleteTuples.Select(tuple => new ClientTupleKeyWithoutCondition {
                        User = tuple.User,
                        Relation = tuple.Relation,
                        Object = tuple.Object,
                    }
                ).ToList(),
            },
            new ClientWriteOptions {
                AuthorizationModelId = authorizationModelId ?? openFgaClient.AuthorizationModelId,
                Transaction = new TransactionOptions {
                    Disable = true,
                    MaxPerChunk = MaxTuplesPerWrite,
                },
                Conflict = new ConflictOptions {
                    OnDuplicateWrites = OnDuplicateWrites.Ignore,
                    OnMissingDeletes = OnMissingDeletes.Ignore,
                },
            },
            ct
        );

        return response.Writes
                       .Concat(response.Deletes)
                       .Where(r => r.Status != ClientWriteStatus.SUCCESS)
                       .ToList();
    }

    #endregion Write/Delete Methods

    #region Helpers

    /// <summary>
    ///     Reads <b>all</b> pages of tuples matching a read request, following OpenFGA's
    ///     continuation token until the store is exhausted. OpenFGA's <c>Read</c> is paginated, so
    ///     a single call only returns the first page; callers that must see every stored tuple
    ///     (entity deletion) would otherwise silently truncate large relation sets.
    /// </summary>
    private async Task<List<Tuple>> ReadAllPagesAsync(
        ClientReadRequest request,
        CancellationToken cancellationToken
    ) {
        var allTuples = new List<Tuple>();
        string? continuationToken = null;
        do {
            var response = await openFgaClient.Read(
                request,
                new ClientReadOptions { ContinuationToken = continuationToken },
                cancellationToken
            );
            allTuples.AddRange(response.Tuples);
            continuationToken = response.ContinuationToken;
        } while (!string.IsNullOrEmpty(continuationToken));

        return allTuples;
    }

    /// <summary>
    ///     De-duplicates tuples by their (User, Relation, Object) identity.
    /// </summary>
    internal static List<TupleKey> DistinctTuples(IEnumerable<TupleKey> tuples)
        => tuples
          .GroupBy(t => (t.User, t.Relation, t.Object))
          .Select(g => g.First())
          .ToList();

    #endregion Helpers
}
