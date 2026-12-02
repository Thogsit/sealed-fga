using System;

namespace SealedFga.Exceptions;

/// <summary>
///     Exception thrown when a request carries an entity ID that cannot be parsed into its
///     strongly-typed ID (e.g. a malformed GUID in the route). Results in HTTP 400 Bad Request.
/// </summary>
public class FgaInvalidIdException(Type idType, Exception innerException)
    : Exception($"The supplied value is not a valid '{idType.Name}'", innerException);
