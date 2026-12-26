namespace Restate.Sdk.Internal;

/// <summary>
///     Refuses options or a token in the place of the request. A request can have any type, so C#
///     accepts them there. The called handler would get them as its input, and they would have no effect.
/// </summary>
internal static class MisplacedArgument
{
    /// <summary>Checks the request of <c>Call&lt;T&gt;</c> or <c>Send</c> in the ingress client.</summary>
    public static void ValidateClientRequest(object? request, string method)
    {
        if (IsOptions(request))
            throw Error(request, $"Write the options after it: {method}(handler, request: null, {OptionsOf(method)}).");
        if (request is CancellationToken)
            throw Error(request, $"Name the token: {method}(handler, ct: token).");
    }

    /// <summary>Checks the value of <c>ResolveSignal</c> in the ingress client.</summary>
    public static void ValidateSignalValue<T>(T value)
    {
        if (IsOptions(value) || value is CancellationToken)
            throw new ArgumentException(
                $"The value is a {value!.GetType().Name}. To resolve without a value, write " +
                "ResolveSignal<object?>(signalId, null, token).", nameof(value));
    }

    /// <summary>
    ///     Checks the request of a call or a send in a handler, also while the journal replays, so that
    ///     a handler that catches the error takes the same way on every attempt.
    /// </summary>
    public static void ValidateHandlerRequest<T>(T request, string method, string? key)
    {
        var target = key is null ? "service, handler" : "service, key, handler";
        if (IsOptions(request))
            throw Error(request, $"Write the options after it: {method}({target}, request: null, {OptionsOf(method)}).");
        if (request is CancellationToken)
            throw Error(request, $"A handler passes no token: {method}({target}).");
    }

    private static bool IsOptions<T>(T value)
    {
        return value is CallOptions or SendOptions;
    }

    private static string OptionsOf(string method)
    {
        return method == "Send" ? "sendOptions" : "callOptions";
    }

    private static ArgumentException Error<T>(T request, string advice)
    {
        return new ArgumentException($"The request is a {request!.GetType().Name}. {advice}", nameof(request));
    }
}
