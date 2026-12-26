using Microsoft.Extensions.Logging;

namespace Restate.Sdk.Internal;

/// <summary>
///     Chooses which failed tries of one step are warnings: the first ones, which show the error, and then one a
///     minute, which shows that the step still fails. A step can fail for ever, and without a pause between
///     its tries. The other tries are logged at Debug.
/// </summary>
internal struct RetryWarnings
{
    private const int FirstTries = 10;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private TimeSpan _last;

    /// <param name="tries">How many tries have failed, this one included.</param>
    /// <param name="elapsed">The time since the first try began.</param>
    public LogLevel LevelOf(int tries, TimeSpan elapsed)
    {
        if (tries > FirstTries && elapsed - _last < Interval)
            return LogLevel.Debug;

        _last = elapsed;
        return LogLevel.Warning;
    }
}
