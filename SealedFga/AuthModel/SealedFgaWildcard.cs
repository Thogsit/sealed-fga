using SealedFga.Util;

namespace SealedFga.AuthModel;

/// <summary>
///     The OpenFGA public wildcard subject <c>type:*</c>: every user of <typeparamref name="TUserId" />'s
///     type. Usable wherever a subject is accepted; on ID types the model declares with a wildcard
///     (<c>[user:*]</c>) the generator also emits a static <c>Wildcard</c> shortcut returning
///     <see cref="Instance" />.
///     <para>
///         This is the only way to write a wildcard subject. String-backed IDs reject <c>*</c>, so a
///         value from a request can never turn into one; the wildcard has to be named in code.
///     </para>
///     <para>
///         All instances for the same <typeparamref name="TUserId" /> are equal, so mock verifications
///         and tuple-operation sets compare them by value.
///     </para>
/// </summary>
/// <typeparam name="TUserId">The ID type whose OpenFGA type the wildcard covers.</typeparam>
public sealed record SealedFgaWildcard<TUserId> : ISealedFgaUser
    where TUserId : ISealedFgaTypeId<TUserId> {
    private SealedFgaWildcard() { }

    /// <summary>The wildcard subject for <typeparamref name="TUserId" />'s OpenFGA type.</summary>
    public static SealedFgaWildcard<TUserId> Instance { get; } = new();

    /// <inheritdoc />
    /// <returns>The subject <c>type:*</c>, e.g. <c>user:*</c>.</returns>
    public string AsOpenFgaIdTupleString() => $"{IdUtil.GetNameByIdType(typeof(TUserId))}:*";

    /// <inheritdoc />
    public override string ToString() => AsOpenFgaIdTupleString();
}
