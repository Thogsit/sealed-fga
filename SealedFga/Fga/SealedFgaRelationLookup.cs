using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using SealedFga.AuthModel;

namespace SealedFga.Fga;

/// <summary>
///     Finds the generated relation constant for a relation name when the object ID type is only
///     known at run time. Relations compare by concrete class, so a provider that matches on
///     <c>XPermissions.can_view</c> only sees a match when it receives the generated instance.
/// </summary>
internal static class SealedFgaRelationLookup {
    private const string TryFromOpenFgaStringMethodName = "TryFromOpenFgaString";

    private static readonly ConcurrentDictionary<(Type IdType, string Relation), object?> Cache = new();

    /// <summary>
    ///     Returns the <see cref="ISealedFgaRelation{TObjId}" /> constant named <paramref name="relation" />
    ///     from the generated relation classes of <paramref name="idType" />, or <c>null</c> when none declares it.
    /// </summary>
    public static object? Find(Type idType, string relation)
        => Cache.GetOrAdd((idType, relation), static key => Lookup(key.IdType, key.Relation));

    private static object? Lookup(Type idType, string relation) {
        var relationInterface = typeof(ISealedFgaRelation<>).MakeGenericType(idType);
        foreach (var candidate in idType.Assembly.GetTypes().Where(relationInterface.IsAssignableFrom)) {
            var tryFrom = candidate.GetMethod(
                TryFromOpenFgaStringMethodName,
                BindingFlags.Public | BindingFlags.Static,
                [typeof(string), candidate.MakeByRefType()]
            );
            if (tryFrom is null) {
                continue;
            }

            object?[] args = [relation, null];
            if ((bool) tryFrom.Invoke(null, args)!) {
                return args[1];
            }
        }

        return null;
    }
}
