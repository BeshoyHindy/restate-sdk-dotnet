using System.Buffers;
using System.Text;
using Microsoft.Extensions.Logging;
using Ed25519Verifier = Restate.Sdk.Internal.Identity.Ed25519.Ed25519;

namespace Restate.Sdk.Internal.Identity;

/// <summary>
///     Verifies Restate request identity (the <c>x-restate-signature-scheme</c> /
///     <c>x-restate-jwt-v1</c> headers) against a configured set of
///     <c>publickeyv1_</c> Ed25519 public keys.
/// </summary>
internal sealed class RequestIdentityVerifier
{
    /// <summary>Header carrying the signature scheme (<c>v1</c> or <c>unsigned</c>).</summary>
    internal const string SignatureSchemeHeader = "x-restate-signature-scheme";

    /// <summary>Header carrying the compact JWT for the <c>v1</c> scheme.</summary>
    internal const string JwtHeader = "x-restate-jwt-v1";

    private const string KeyPrefix = "publickeyv1_";
    private const string SchemeV1 = "v1";
    private const string SchemeUnsigned = "unsigned";

    /// <summary>Upper bound on accepted token length; real tokens are a few hundred characters.</summary>
    private const int MaxTokenLength = 8 * 1024;

    private readonly IdentityPublicKey[] _keys;
    private readonly TimeProvider _timeProvider;

    // When each refusal was logged for the last time, or 0.
    private readonly long[] _loggedAt = new long[Enum.GetValues<IdentityRefusal>().Length];

    private RequestIdentityVerifier(IdentityPublicKey[] keys, TimeProvider timeProvider)
    {
        _keys = keys;
        _timeProvider = timeProvider;
    }

    /// <summary>
    ///     Creates a verifier from serialized identity keys of the form
    ///     <c>publickeyv1_&lt;base58btc(32-byte Ed25519 public key)&gt;</c>.
    /// </summary>
    /// <param name="keys">The serialized identity keys; at least one is required.</param>
    /// <param name="timeProvider">Clock used for <c>exp</c>/<c>nbf</c> validation; defaults to the system clock.</param>
    /// <returns>The verifier.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="keys" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">A key is malformed, or <paramref name="keys" /> is empty.</exception>
    public static RequestIdentityVerifier FromKeys(IReadOnlyList<string> keys, TimeProvider? timeProvider = null)
    {
        return new RequestIdentityVerifier(ParseKeys(keys), timeProvider ?? TimeProvider.System);
    }

    /// <summary>
    ///     Parses and validates serialized identity keys. Also used by the
    ///     <c>WithIdentityKeys</c> configuration surfaces to validate keys eagerly, so malformed
    ///     keys fail at the configuring call site instead of later inside <c>Build</c>/<c>AddRestate</c>.
    /// </summary>
    /// <param name="keys">The serialized identity keys; at least one is required.</param>
    /// <returns>The parsed keys.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="keys" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">A key is malformed, or <paramref name="keys" /> is empty.</exception>
    internal static IdentityPublicKey[] ParseKeys(IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0)
        {
            throw new ArgumentException("At least one identity key is required.", nameof(keys));
        }

        var parsed = new IdentityPublicKey[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            string key = keys[i];
            if (string.IsNullOrEmpty(key) || !key.StartsWith(KeyPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Invalid identity key '{key}': expected the '{KeyPrefix}' prefix.", nameof(keys));
            }

            byte[]? publicKey = Base58.Decode(key.AsSpan(KeyPrefix.Length));
            if (publicKey is null)
            {
                throw new ArgumentException(
                    $"Invalid identity key '{key}': the key body is not valid base58.", nameof(keys));
            }

            if (publicKey.Length != Ed25519Verifier.PublicKeySize)
            {
                throw new ArgumentException(
                    $"Invalid identity key '{key}': decoded to {publicKey.Length} bytes, expected {Ed25519Verifier.PublicKeySize}.",
                    nameof(keys));
            }

            if (Ed25519Verifier.HasSmallOrder(publicKey))
            {
                throw new ArgumentException(
                    $"Invalid identity key '{key}': anybody can sign for this public key. Is it a placeholder?",
                    nameof(keys));
            }

            // The JWT `kid` is the full serialized key, prefix included.
            parsed[i] = new IdentityPublicKey(Encoding.UTF8.GetBytes(key), publicKey);
        }

        return parsed;
    }

    /// <summary>
    ///     Verifies a request. Never throws.
    /// </summary>
    /// <param name="scheme">The <c>x-restate-signature-scheme</c> header value, or <see langword="null" /> if absent.</param>
    /// <param name="token">The <c>x-restate-jwt-v1</c> header value, or <see langword="null" /> if absent.</param>
    /// <param name="path">The request path the token must be scoped to (for example <c>/invoke/Greeter/Greet</c>).</param>
    /// <returns><see langword="true" /> if the request is authentic; otherwise <see langword="false" />.</returns>
    /// <remarks>The compiled Restate.Sdk.Lambda up to 0.6.2 calls this method.</remarks>
    public bool Verify(string? scheme, string? token, string path)
    {
        return Check(scheme, token, path) == IdentityRefusal.None;
    }

    /// <summary>Does what <see cref="Verify" /> does, and tells why a request is refused.</summary>
    public IdentityRefusal Check(string? scheme, string? token, string path)
    {
        // Keys are configured, so only the "v1" scheme is acceptable:
        // "unsigned", missing, or unknown schemes are all rejected.
        if (string.IsNullOrEmpty(scheme) || string.Equals(scheme, SchemeUnsigned, StringComparison.Ordinal))
        {
            return IdentityRefusal.NotSigned;
        }

        if (!string.Equals(scheme, SchemeV1, StringComparison.Ordinal))
        {
            return IdentityRefusal.UnknownScheme;
        }

        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
        {
            return IdentityRefusal.Malformed;
        }

        // Rent by the worst-case size instead of pre-scanning the token: GetByteCount would
        // walk the (up to 8 KB) string once just to size the rent, then GetBytes walks it again.
        byte[] rented = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(token.Length));
        try
        {
            int written = Encoding.UTF8.GetBytes(token, rented);
            long nowUnixSeconds = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            return JwtV1.Check(rented.AsSpan(0, written), _keys, path, nowUnixSeconds);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    ///     Logs why a request was refused. Anybody can send such requests, so there is at most one entry for
    ///     each reason and minute, and it has nothing that the caller sent.
    /// </summary>
    public void LogRefusal(ILogger logger, IdentityRefusal refusal)
    {
        long now = _timeProvider.GetTimestamp();
        ref long loggedAt = ref _loggedAt[(int)refusal];
        long last = Volatile.Read(ref loggedAt);
        if ((last != 0 && _timeProvider.GetElapsedTime(last, now) < TimeSpan.FromMinutes(1)) ||
            Interlocked.CompareExchange(ref loggedAt, now, last) != last)
        {
            return;
        }

        Log.RequestRefused(logger, refusal switch
        {
            IdentityRefusal.NotSigned => "it is not signed",
            IdentityRefusal.UnknownScheme => "it has an unknown signature scheme",
            IdentityRefusal.RepeatedHeader => "it has an identity header more than once",
            IdentityRefusal.UnknownKey => "its token names a key that is not configured here",
            IdentityRefusal.WrongSignature => "the signature of its token is wrong",
            IdentityRefusal.Expired => "its token has expired, so compare the clock with that of the Restate server",
            IdentityRefusal.NotYetValid =>
                "its token is not valid yet, so compare the clock with that of the Restate server",
            IdentityRefusal.WrongPath => "its token is for another path",
            _ => "its token is malformed"
        });
    }
}

/// <summary>A configured identity key: the UTF-8 <c>kid</c> (full serialized key) and the raw public key.</summary>
internal sealed class IdentityPublicKey
{
    public IdentityPublicKey(byte[] kidUtf8, byte[] publicKey)
    {
        KidUtf8 = kidUtf8;
        PublicKey = publicKey;
    }

    /// <summary>UTF-8 bytes of the full serialized key (<c>publickeyv1_...</c>), matched against the JWT <c>kid</c>.</summary>
    public byte[] KidUtf8 { get; }

    /// <summary>The raw 32-byte Ed25519 public key.</summary>
    public byte[] PublicKey { get; }
}
