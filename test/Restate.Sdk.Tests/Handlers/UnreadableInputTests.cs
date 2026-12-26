using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.Serde;
using Restate.Sdk.Tests.Wire;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Handlers;

[Service]
public class NullableInputService
{
    [Handler]
    public Task<string> Text(Context ctx, string? text) => Task.FromResult(text ?? "none");

    [Handler]
    public Task<string> Number(Context ctx, int? number) => Task.FromResult($"{number}");
}

/// <summary>
///     An input that no attempt can read fails the invocation, because retries would block the object key.
///     A mistake in the app's own types is retried, because a new deployment repairs it.
/// </summary>
public partial class UnreadableInputTests
{
    private const string Prefix = "Failed to deserialize input: ";

    private static readonly JsonSerializerOptions Reflection =
        RestateJson.Build(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Theory]
    [InlineData("", "the body is empty, but the handler needs a value")]
    [InlineData("null", "the value is null, but the handler needs a value")]
    [InlineData(" null\n", "the value is null, but the handler needs a value")]
    [InlineData("{\"secret", "the body cannot be read as JSON (line 1, byte 8)")]
    [InlineData("{\"name\":\"a\",\n\"age\":\"secret\"}", "the JSON does not fit the type of the input (line 2, byte 14)")]
    [InlineData("\"secret\"", "the JSON does not fit the type of the input (line 1, byte 8)")]
    [InlineData("{}", "required properties are missing: 'name', 'age'")]
    public async Task Object_FailsWithTheReason(string body, string reason)
    {
        await AssertFails(Generated<Person>(), body, reason);
    }

    [Theory]
    [InlineData("", "the body is empty, but the handler needs a value")]
    [InlineData("null", "the value is null, but the handler needs a value")]
    [InlineData("\"secret\"", "the JSON does not fit the type of the input (line 1, byte 8)")]
    [InlineData("3000000000", "the JSON does not fit the type of the input (line 1, byte 10)")]
    public async Task Number_FailsWithTheReason(string body, string reason)
    {
        await AssertFails(Generated<int>(), body, reason);
    }

    [Fact]
    public async Task NameThatTheCallerChose_IsNotInTheMessage()
    {
        await AssertFails(Generated<Dictionary<string, int>>(), "{\"secret\":\"x\"}",
            "the JSON does not fit the type of the input (line 1, byte 13)");
        await AssertFails(Generated<Dictionary<string, Person>>(), "{\"secret\":{}}",
            "required properties are missing: 'name', 'age'");
    }

    [Theory]
    [InlineData("{\"side\":1}",
        "the JSON has no type discriminator, or it is not the first property")]
    [InlineData("{\"side\":1,\"$type\":\"square\"}",
        "the JSON has no type discriminator, or it is not the first property")]
    [InlineData("{\"$type\":\"secret\"}", "the JSON does not fit the type of the input (line 1, byte 18)")]
    public async Task BaseClassWithoutAKnownDiscriminator_Fails(string body, string reason)
    {
        await AssertFails(Generated<Shape>(), body, reason);
    }

    [Theory]
    [InlineData("\"secret\"", "a value is not valid (FormatException)")]
    [InlineData("1", "the JSON does not fit the type of the input (line 1, byte 1)")]
    public async Task ConverterThatRefusesTheValue_Fails(string body, string reason)
    {
        await AssertFails(Generated<Sku>(), body, reason);
    }

    [Fact]
    public async Task ConstructorThatRefusesTheValue_Fails()
    {
        await AssertFails(Generated<Email>(), "{\"value\":\"secret\"}", "a value is not valid (ArgumentException)");
    }

    [Fact]
    public async Task TerminalExceptionOfAConverter_KeepsItsMessageAndCode()
    {
        var (outcome, message) = await Attempt(_ => throw new TerminalException("Version 3 is too new.", 422), "1");

        Assert.Equal("failed 422", outcome);
        Assert.Equal("Version 3 is too new.", message);
    }

    [Fact]
    public async Task TypeMissingInTheJsonContext_IsRetried()
    {
        var options = RestateJson.Build(OtherTypesContext.Default.Options);

        await AssertRetried(Generated<Person>(options), "{\"name\":\"a\",\"age\":1}");
        await AssertRetried(Generated<Person>(options), "null");
        await AssertRetried(Generated<Person>(options), "");
    }

    [Fact]
    public async Task TypeThatJsonCannotCreate_IsRetried()
    {
        await AssertRetried(Generated<NoUsableConstructor>(), "{}");
    }

    [Fact]
    public async Task TypeWithTwoPropertiesOfOneName_IsRetried()
    {
        await AssertRetried(Generated<SameNameTwice>(), "{\"a\":1}");
    }

    [Theory]
    [InlineData(typeof(FileNotFoundException))]
    [InlineData(typeof(TypeLoadException))]
    [InlineData(typeof(MissingMethodException))]
    [InlineData(typeof(NotImplementedException))]
    [InlineData(typeof(OutOfMemoryException))]
    public async Task ProgramThatIsIncomplete_IsRetried(Type exception)
    {
        await AssertRetried(_ => throw (Exception)Activator.CreateInstance(exception)!, "1");
    }

    /// <summary>A converter can have a bug, or look something up that is away for a moment.</summary>
    [Theory]
    [InlineData(typeof(NullReferenceException))]
    [InlineData(typeof(InvalidCastException))]
    [InlineData(typeof(KeyNotFoundException))]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(IOException))]
    public async Task ExceptionThatDoesNotBlameTheValue_IsRetried(Type exception)
    {
        await AssertRetried(_ => throw (Exception)Activator.CreateInstance(exception)!, "1");
    }

    [Theory]
    [InlineData(typeof(OverflowException))]
    [InlineData(typeof(ArgumentOutOfRangeException))]
    public async Task ExceptionThatBlamesTheValue_Fails(Type exception)
    {
        await AssertFails(
            _ => throw (Exception)Activator.CreateInstance(exception)!, "1", $"a value is not valid ({exception.Name})");
    }

    /// <summary>The message of System.Text.Json in an app that sets UseSystemResourceKeys.</summary>
    [Fact]
    public async Task MissingDiscriminator_NamedByItsResourceKey_Fails()
    {
        await AssertFails(
            _ => throw new NotSupportedException("DeserializationMustSpecifyTypeDiscriminator, Shape Path: $ | LineNumber: 0."),
            "{\"side\":1}", "the JSON has no type discriminator, or it is not the first property");
    }

    [Theory]
    [InlineData("Text", "", null)]
    [InlineData("Text", "null", null)]
    [InlineData("Text", "\"a\"", "a")]
    [InlineData("Number", "", null)]
    [InlineData("Number", "null", null)]
    [InlineData("Number", "1", 1)]
    public void HandlerWithANullableParameter_GetsNull(string name, string body, object? expected)
    {
        var handler = ServiceDefinitionRegistry.TryGet(typeof(NullableInputService))!
            .Handlers.Single(handler => handler.Name == name);

        Assert.Equal(expected, handler.InputDeserializer!(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(body))));
    }

    /// <summary>An earlier attempt read this input and went on, so the code has changed since.</summary>
    [Fact]
    public async Task InputThatAnEarlierAttemptCouldRead_IsRetried()
    {
        var sleep = Frame.Of(MessageType.SleepCommand, new Gen.SleepCommandMessage { ResultCompletionId = 1 });

        var (outcome, _) = await Attempt(Generated<int>(), "\"text\"", sleep);

        Assert.Equal("error 500", outcome);
    }

    /// <summary>A cancellation is in the journal too, but it does not show that the handler ever ran.</summary>
    [Fact]
    public async Task InvocationThatWasCancelled_StillFails()
    {
        var cancel = Frame.Of(
            MessageType.SignalNotification, new Gen.SignalNotificationMessage { Idx = 1, Void = new Gen.Void() });

        var (outcome, _) = await Attempt(Generated<int>(), "\"text\"", cancel);

        Assert.Equal("failed 400", outcome);
    }

    /// <summary>What the source generator of 0.4.2 to 0.6.1 wrote into the user's assembly.</summary>
    private static Func<ReadOnlySequence<byte>, object?> Generated<T>(JsonSerializerOptions? options = null)
    {
        options ??= Reflection;
        return data =>
        {
            var r = new Utf8JsonReader(data);
            return JsonSerializer.Deserialize(ref r, options.GetTypeInfo(typeof(T))) ??
                   throw new InvalidOperationException("Deserialization returned null");
        };
    }

    private static async Task AssertFails(
        Func<ReadOnlySequence<byte>, object?> deserializer, string body, string reason)
    {
        var (outcome, message) = await Attempt(deserializer, body);

        Assert.Equal("failed 400", outcome);
        Assert.Equal(Prefix + reason, message);
        Assert.DoesNotContain("secret", message, StringComparison.Ordinal);
    }

    private static async Task AssertRetried(
        Func<ReadOnlySequence<byte>, object?> deserializer, string body)
    {
        Assert.Equal("error 500", (await Attempt(deserializer, body)).Outcome);
    }

    private static async Task<(string Outcome, string? Message)> Attempt(
        Func<ReadOnlySequence<byte>, object?> deserializer, string body, params Frame[] later)
    {
        var journal = new List<Frame>
        {
            Frame.Of(MessageType.InputCommand, new Gen.InputCommandMessage
            {
                Value = new Gen.Value { Content = ByteString.CopyFromUtf8(body) }
            })
        };
        journal.AddRange(later);
        var start = Frame.Of(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("unreadable"),
            DebugId = "inv_unreadable",
            KnownEntries = (uint)journal.Count
        });
        byte[] request = [.. start.Encode(), .. journal.SelectMany(entry => entry.Encode())];

        var handler = new HandlerDefinition
        {
            Name = "Handle",
            IsShared = false,
            Invoker = (_, _, _, _) => throw new InvalidOperationException("The handler must not run."),
            InputDeserializer = deserializer
        };
        var service = new ServiceDefinition
        {
            Name = "Unreadable",
            Type = ServiceType.Service,
            Factory = _ => new object(),
            Handlers = [handler]
        };
        using var response = new MemoryStream();
        await new InvocationHandler().HandleAsync(
            PipeReader.Create(new MemoryStream(request)), PipeWriter.Create(response), service, handler,
            new NoServices(), ServiceProtocolVersion.V6, CancellationToken.None);

        var result = new ServerJournal("");
        foreach (var frame in Frame.ParseAll(response.ToArray()))
            result.Record(frame);
        return (result.Outcome, result.FailureMessage);
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    public class Person
    {
        public required string Name { get; init; }
        public required int Age { get; init; }
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Square), "square")]
    public abstract class Shape;

    public class Square : Shape
    {
        public int Side { get; init; }
    }

    [JsonConverter(typeof(SkuConverter))]
    public record Sku(string Text);

    public class SkuConverter : JsonConverter<Sku>
    {
        public override Sku Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            throw new FormatException($"'{reader.GetString()}' is not a SKU.");
        }

        public override void Write(Utf8JsonWriter writer, Sku value, JsonSerializerOptions options)
        {
            throw new NotImplementedException();
        }
    }

    public record Email(string Value)
    {
        public string Value { get; } = Value.Contains('@')
            ? Value
            : throw new ArgumentException($"'{Value}' is not an address.");
    }

    public class NoUsableConstructor
    {
        private NoUsableConstructor()
        {
        }
    }

    public class SameNameTwice
    {
        [JsonPropertyName("a")] public int First { get; init; }
        [JsonPropertyName("a")] public int Second { get; init; }
    }

    [JsonSerializable(typeof(Square))]
    private sealed partial class OtherTypesContext : JsonSerializerContext;
}
