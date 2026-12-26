using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Endpoint;

namespace Restate.Sdk.Internal;

/// <summary>Reads the input of an invocation, and decides whether a failure is worth another attempt.</summary>
internal static class InputReader
{
    // The text that the generated code of every version throws for null, in an InvalidOperationException.
    private const string NullResult = "Deserialization returned null";

    // The start of the list in the message of System.Text.Json. The names come from the type, not from the caller.
    private const string MissingProperties = "was missing required properties including: ";

    /// <exception cref="TerminalException">
    ///     The input is wrong. Every attempt would fail, and block the key of a virtual object meanwhile.
    ///     Any other exception means that a new deployment can repair it.
    /// </exception>
    public static object? Read(
        HandlerDefinition handler, ReadOnlyMemory<byte> input, bool readBefore, ILogger logger, string serviceName,
        string invocationId)
    {
        if (handler.InputDeserializer is null)
            return null;

        try
        {
            return handler.InputDeserializer(new ReadOnlySequence<byte>(input));
        }
        // An earlier attempt could read the same input, so the code has changed since.
        catch (Exception ex) when (!readBefore && ex is not TerminalException && !IsMistakeOfTheApp(ex))
        {
            Log.InputUnreadable(logger, ex, serviceName, handler.Name, invocationId);
            throw new TerminalException($"Failed to deserialize input: {Describe(ex, input.Span)}", ex, 400);
        }
    }

    private static bool IsMistakeOfTheApp(Exception ex)
    {
        return ex switch
        {
            // A type that JSON cannot create, or that is missing in the JsonSerializerContext.
            NotSupportedException => !LacksDiscriminator(ex),
            // Types or options that contradict each other, such as two properties with one name.
            InvalidOperationException => ex.Message != NullResult,
            // Code or a file that is missing, a lack of memory, or work that was stopped.
            NotImplementedException or TypeInitializationException or TypeLoadException or MemberAccessException
                or BadImageFormatException or FileNotFoundException or FileLoadException or OutOfMemoryException
                or OperationCanceledException => true,
            // What the value of a caller makes System.Text.Json, a converter or a constructor throw.
            JsonException or FormatException or ArgumentException or OverflowException => false,
            // Anything else can be a bug or an outage of the app, which a new deployment repairs.
            _ => true
        };
    }

    // System.Text.Json has no exception type of its own for this mistake of the caller. The second text is
    // the message in an app that sets UseSystemResourceKeys.
    private static bool LacksDiscriminator(Exception ex)
    {
        return ex is NotSupportedException &&
               (ex.Message.Contains("must specify a type discriminator", StringComparison.Ordinal) ||
                ex.Message.Contains("DeserializationMustSpecifyTypeDiscriminator", StringComparison.Ordinal));
    }

    /// <summary>What is wrong, without anything that the caller sent. The log has the exception itself.</summary>
    private static string Describe(Exception ex, ReadOnlySpan<byte> input)
    {
        if (input.IsEmpty)
            return "the body is empty, but the handler needs a value";
        if (ex.Message == NullResult || input.Trim(" \t\r\n"u8).SequenceEqual("null"u8))
            return "the value is null, but the handler needs a value";
        if (LacksDiscriminator(ex))
            return "the JSON has no type discriminator, or it is not the first property";
        if (ex is not JsonException json)
            return $"a value is not valid ({ex.GetType().Name})";

        var missing = json.Message.IndexOf(MissingProperties, StringComparison.Ordinal);
        if (missing >= 0)
            return $"required properties are missing: {json.Message[(missing + MissingProperties.Length)..].TrimEnd('.')}";

        // System.Text.Json wraps the exception of its parser, which is a JsonException too.
        var problem = json.InnerException is JsonException
            ? "the body cannot be read as JSON"
            : "the JSON does not fit the type of the input";
        return json is { LineNumber: { } line, BytePositionInLine: { } position }
            ? $"{problem} (line {line + 1}, byte {position})"
            : problem;
    }
}
