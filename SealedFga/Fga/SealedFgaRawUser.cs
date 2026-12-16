using System;
using SealedFga.AuthModel;
using SealedFga.Util;

namespace SealedFga.Fga;

/// <summary>
///     A subject known only as its OpenFGA string (e.g. from a claim), for hooks that take an
///     <see cref="ISealedFgaUser" />. <see cref="From" /> prefers the strongly typed ID, so a provider
///     sees the same value a typed call would pass; usersets, wildcards and unregistered types stay raw.
/// </summary>
internal sealed record SealedFgaRawUser(string Value) : ISealedFgaUser {
    public string AsOpenFgaIdTupleString() => Value;

    public static ISealedFgaUser From(string rawUser) {
        var separatorIndex = rawUser.IndexOf(':');
        if (separatorIndex <= 0 || rawUser.Contains('#') || rawUser.EndsWith(":*", StringComparison.Ordinal)) {
            return new SealedFgaRawUser(rawUser);
        }

        var idType = IdUtil.FindIdTypeByName(rawUser[..separatorIndex]);
        if (idType is null) {
            return new SealedFgaRawUser(rawUser);
        }

        try {
            return IdUtil.ParseId(idType, rawUser[(separatorIndex + 1)..]) as ISealedFgaUser
                   ?? new SealedFgaRawUser(rawUser);
        } catch (Exception ex) when (ex is FormatException or OverflowException) {
            return new SealedFgaRawUser(rawUser);
        }
    }
}
