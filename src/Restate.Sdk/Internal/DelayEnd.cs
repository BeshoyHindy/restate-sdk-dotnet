namespace Restate.Sdk.Internal;

/// <summary>
///     The time at which a delay or a sleep ends. Restate writes the start of a delayed invocation as
///     text, which fails after the year 9999: the answer breaks off, and a server of version 1.7 stops.
/// </summary>
internal static class DelayEnd
{
    private const string TooLong = "The delay must end before the end of the year 9999.";

    /// <summary>
    ///     The latest end that the client accepts. Restate adds the delay to its own clock, which is a
    ///     little later than this one, so a minute is left for the difference.
    /// </summary>
    private static readonly DateTimeOffset s_clientLimit = new(9999, 12, 31, 23, 59, 0, TimeSpan.Zero);

    /// <summary>
    ///     The longest delay in a handler. It does not depend on the clock, because a handler must take
    ///     the same way on every attempt. The date is one before which no handler ran with this SDK.
    /// </summary>
    private static readonly TimeSpan s_handlerLimit =
        DateTimeOffset.MaxValue - new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Checks the delay of a send in the ingress client. Restate refuses a negative one.</summary>
    public static void ValidateClientDelay(TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        if (delay > s_clientLimit - DateTimeOffset.UtcNow)
            throw new ArgumentOutOfRangeException(nameof(delay), delay, TooLong);
    }

    /// <summary>Checks a delay or a sleep in a handler, also while the journal replays.</summary>
    public static void ValidateHandlerDelay(TimeSpan? delay)
    {
        if (delay > s_handlerLimit)
            throw new ArgumentOutOfRangeException(nameof(delay), delay, TooLong);
    }

    /// <summary>
    ///     The end of a delay or a sleep in a handler, in milliseconds since 1970. A negative one ends
    ///     now: <c>ctx.Sleep(deadline - now)</c> is negative once the deadline has passed.
    /// </summary>
    public static ulong Of(TimeSpan delay)
    {
        var now = DateTimeOffset.UtcNow;
        var end = delay <= TimeSpan.Zero ? now
            : delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue
            : now + delay;
        return (ulong)end.ToUnixTimeMilliseconds();
    }
}
