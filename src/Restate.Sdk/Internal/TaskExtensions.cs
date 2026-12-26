namespace Restate.Sdk.Internal;

internal static class TaskExtensions
{
    /// <summary>
    ///     Marks a failure of the task as observed. The handler may never await what it started, and
    ///     its failure must not raise <see cref="TaskScheduler.UnobservedTaskException" /> then.
    ///     Awaiting the task still throws.
    /// </summary>
    public static TTask Observed<TTask>(this TTask task) where TTask : Task
    {
        if (task.IsCompleted)
            _ = task.Exception;
        else
            _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        return task;
    }
}
