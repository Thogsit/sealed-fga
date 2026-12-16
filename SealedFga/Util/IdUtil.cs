using System;
using System.Collections.Concurrent;

namespace SealedFga.Util;

public static class IdUtil {
    // Concurrent: every consumer assembly registers its IDs from a module initializer, which runs
    // when that assembly is first touched — possibly while request threads are already reading.
    private static readonly ConcurrentDictionary<Type, string> IdTypeToNameMap = new();
    private static readonly ConcurrentDictionary<Type, Func<string, object>> IdTypeToParseMethodMap = new();

    public static void RegisterIdType(Type idType, string typeName) => IdTypeToNameMap[idType] = typeName;

    public static string GetNameByIdType(Type idType) => IdTypeToNameMap[idType];

    /// <summary>Reverse lookup of <see cref="RegisterIdType" />: the ID type registered for an OpenFGA type name.</summary>
    internal static Type? FindIdTypeByName(string typeName) {
        foreach (var (idType, name) in IdTypeToNameMap) {
            if (name == typeName) {
                return idType;
            }
        }

        return null;
    }

    public static void RegisterIdTypeParseMethod(Type idType, Func<string, object> parseMethod)
        => IdTypeToParseMethodMap[idType] = parseMethod;

    public static TObjId ParseId<TObjId>(string id) where TObjId : notnull {
        if (!IdTypeToParseMethodMap.TryGetValue(typeof(TObjId), out var parseMethod)) {
            throw new InvalidOperationException($"No parse method registered for ID type {typeof(TObjId).Name}");
        }

        return (TObjId) parseMethod(id);
    }

    public static object ParseId(Type idType, string id) {
        if (!IdTypeToParseMethodMap.TryGetValue(idType, out var parseMethod)) {
            throw new InvalidOperationException($"No parse method registered for ID type {idType.Name}");
        }

        return parseMethod(id);
    }

    /// <summary>
    ///     Returns <paramref name="value" /> unchanged if it is usable as the ID part of an OpenFGA
    ///     <c>type:id</c> string, and throws otherwise. String-backed IDs are the only ones that can
    ///     carry OpenFGA's own syntax: <c>*</c> turns a subject into the public wildcard
    ///     (<c>user:*</c>), <c>#</c> turns it into a userset (<c>agency:x#Member</c>), and <c>:</c>
    ///     or whitespace make the string ambiguous. An empty ID yields the type-only form
    ///     (<c>agency:</c>), which OpenFGA reads as a filter over every object of the type.
    /// </summary>
    /// <param name="value">The raw string ID.</param>
    /// <returns><paramref name="value" />, guaranteed non-empty and free of OpenFGA syntax.</returns>
    /// <exception cref="FormatException">The value is null, empty, or contains a reserved character.</exception>
    public static string EnsureValidStringId(string? value) {
        if (string.IsNullOrEmpty(value)) {
            throw new FormatException("A string-backed SealedFGA ID must not be null or empty.");
        }

        foreach (var c in value) {
            if (c is ':' or '#' or '*' || char.IsWhiteSpace(c)) {
                throw new FormatException(
                    "A string-backed SealedFGA ID must not contain ':', '#', '*' or whitespace: these are "
                    + "OpenFGA tuple syntax and would change what the tuple means."
                );
            }
        }

        return value;
    }
}
