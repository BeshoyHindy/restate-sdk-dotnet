namespace Restate.Sdk.Internal.StateMachine;

/// <summary>
///     Settles a <c>RunAsync</c> that failed with an exception that is not terminal. The journal has
///     no result for it, so it is no outcome a handler may act on: a combinator throws the cause, which
///     ends the attempt, and the next attempt executes the run again.
/// </summary>
/// <param name="cause">What the closure, or the serialization of its result, threw.</param>
internal sealed class RunWithoutResultException(Exception cause) : Exception(cause.Message, cause);
