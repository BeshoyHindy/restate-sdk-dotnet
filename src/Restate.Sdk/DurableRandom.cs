using System.Buffers.Binary;
using System.Numerics;

namespace Restate.Sdk;

/// <summary>
///     Deterministic random number generator seeded per invocation.
///     Produces the same sequence on every replay, making it safe for durable execution.
/// </summary>
/// <remarks>
///     From service protocol V6 the seed is the <c>random_seed</c> the server sends on the
///     StartMessage. That field does not exist below V6, so on a V5 stream the seed is derived
///     from the invocation id instead: SHA-256 of the raw invocation id, read as a big-endian
///     64-bit integer. That derivation is the <c>sha2_random_seed</c> feature of
///     <c>sdk-shared-core</c>, which is off by default and enabled by the Python, Rust and Ruby
///     SDKs but not by TypeScript. The generator is xoshiro256++, seeded with all 64 bits
///     through SplitMix64, as in the TypeScript SDK. For the same seed, <see cref="NextGuid" /> and
///     <see cref="NextDouble" /> give the values of its <c>uuidv4()</c> and <c>random()</c>.
/// </remarks>
public sealed class DurableRandom
{
    private ulong _s0, _s1, _s2, _s3;

    internal DurableRandom(ulong seed)
    {
        _s0 = SplitMix64(ref seed);
        _s1 = SplitMix64(ref seed);
        _s2 = SplitMix64(ref seed);
        _s3 = SplitMix64(ref seed);
    }

    /// <summary>Returns a non-negative random integer.</summary>
    public int Next()
    {
        return Next(0, int.MaxValue);
    }

    /// <summary>Returns a non-negative random integer less than <paramref name="maxExclusive" />.</summary>
    public int Next(int maxExclusive)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxExclusive);
        return Next(0, maxExclusive);
    }

    /// <summary>Returns a random integer within the specified range.</summary>
    public int Next(int minInclusive, int maxExclusive)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minInclusive, maxExclusive);

        // Scales the upper 32 bits to the range; any two values differ in probability by at most 2^-32.
        var range = (ulong)((long)maxExclusive - minInclusive);
        return (int)(minInclusive + (long)(((NextUInt64() >> 32) * range) >> 32));
    }

    /// <summary>Returns a random double between 0.0 and 1.0.</summary>
    public double NextDouble()
    {
        const ulong lower53Bits = (1UL << 53) - 1;
        return (NextUInt64() & lower53Bits) / (double)(1UL << 53);
    }

    /// <summary>Returns a deterministic version-4 GUID (RFC 4122).</summary>
    public Guid NextGuid()
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, NextUInt64());
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], NextUInt64());

        // RFC 4122 version 4 — set version and variant bits.
        // Use big-endian constructor so byte layout matches UUID string directly:
        // bytes[6] high nibble = version (4), bytes[8] high bits = variant (10xx)
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes, true);
    }

    private ulong NextUInt64()
    {
        var result = BitOperations.RotateLeft(_s0 + _s3, 23) + _s0;
        var t = _s1 << 17;

        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = BitOperations.RotateLeft(_s3, 45);

        return result;
    }

    private static ulong SplitMix64(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return z ^ (z >> 31);
    }
}
