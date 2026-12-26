namespace Restate.Sdk.Internal.Identity;

/// <summary>Why a request did not pass the identity check. The log says it, the answer does not.</summary>
internal enum IdentityRefusal
{
    None,
    NotSigned,
    UnknownScheme,
    RepeatedHeader,
    Malformed,
    UnknownKey,
    WrongSignature,
    Expired,
    NotYetValid,
    WrongPath
}
