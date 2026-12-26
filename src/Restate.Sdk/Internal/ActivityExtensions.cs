using System.Diagnostics;

namespace Restate.Sdk.Internal;

internal static class ActivityExtensions
{
    /// <summary>Marks the span as failed, and adds the exception as OpenTelemetry describes it.</summary>
    public static void Fail(this Activity activity, Exception exception)
    {
        activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        // Only a span that somebody records is worth the text of the stack.
        if (activity.IsAllDataRequested)
            activity.AddException(exception);
    }
}
