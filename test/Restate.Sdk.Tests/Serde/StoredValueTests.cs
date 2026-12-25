using System.IO.Pipelines;
using Google.Protobuf;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Serde;

public sealed class StoredPreferences
{
    public string? Theme { get; set; } = "dark";
    public int? Limit { get; set; } = 10;
    public required string? Note { get; set; }
}

/// <summary>Stores a value and reports what it reads, for the tests that pin the stored bytes.</summary>
[VirtualObject(Name = "StoredValues")]
public class StoredValuesObject
{
    private static readonly StateKey<StoredPreferences> Preferences = new("preferences");
    private static readonly StateKey<(int Id, string? Name)> Order = new("order");

    [Handler]
    public async Task<StoredPreferences> ClearPreferences(ObjectContext ctx)
    {
        var cleared = new StoredPreferences { Theme = null, Limit = null, Note = null };
        ctx.Set(Preferences, cleared);
        return await ctx.Run("clear", () => cleared);
    }

    [Handler]
    public async Task<string> DescribePreferences(ObjectContext ctx)
    {
        var stored = (await ctx.Get(Preferences))!;
        return $"theme={stored.Theme ?? "null"} hasLimit={stored.Limit.HasValue}";
    }

    [Handler]
    public async Task<(int Id, string? Name)> CreateOrder(ObjectContext ctx)
    {
        (int Id, string? Name) order = (42, null);
        ctx.Set(Order, order);
        return await ctx.Run("create", () => order);
    }

    [Handler]
    public async Task<string> DescribeOrder(ObjectContext ctx)
    {
        var (id, name) = await ctx.Get(Order);
        return $"id={id} name={name ?? "null"}";
    }
}

/// <summary>
///     Pins the JSON of values in state, in the journal and in responses. Another version of a
///     service reads these bytes later, so a change here is a change of a stored format.
/// </summary>
public class StoredValueTests
{
    [Fact]
    public async Task NullProperties_AreStoredAsNull()
    {
        const string expected = """{"theme":null,"limit":null,"note":null}""";

        var frames = await InvokeAsync("ClearPreferences");

        Assert.Equal(expected, StateWritten(frames));
        Assert.Equal(expected, RunResult(frames));
        Assert.Equal(expected, Output(frames));
    }

    [Fact]
    public async Task NullProperties_ReadBackAsNull()
    {
        var stored = StateWritten(await InvokeAsync("ClearPreferences"));

        var frames = await InvokeAsync("DescribePreferences", ("preferences", stored));

        Assert.Equal("\"theme=null hasLimit=False\"", Output(frames));
    }

    [Fact]
    public async Task StateWithoutItsNullProperties_StillReads()
    {
        // The form 0.5.0 stored: null properties left out.
        var frames = await InvokeAsync("DescribePreferences", ("preferences", """{"limit":5,"note":"n"}"""));

        Assert.Equal("\"theme=dark hasLimit=True\"", Output(frames));
    }

    [Fact]
    public async Task ValueTuple_IsStoredWithItsElements()
    {
        const string expected = """{"item1":42,"item2":null}""";

        var frames = await InvokeAsync("CreateOrder");

        Assert.Equal(expected, StateWritten(frames));
        Assert.Equal(expected, RunResult(frames));
        Assert.Equal(expected, Output(frames));
    }

    [Theory]
    [InlineData("""{"item1":42,"item2":"order"}""", "\"id=42 name=order\"")]
    [InlineData("{}", "\"id=0 name=null\"")] // The form 0.5.0 stored: the elements are lost, but the state reads.
    public async Task ValueTuple_ReadsBack(string stored, string expected)
    {
        Assert.Equal(expected, Output(await InvokeAsync("DescribeOrder", ("order", stored))));
    }

    [Fact]
    public async Task ValueTuple_IsTheSameWhenItsRunIsReplayed()
    {
        var first = await InvokeAsync("CreateOrder");

        var replay = await InvokeAsync("CreateOrder", [
            (MessageType.SetStateCommand, Payload(first, MessageType.SetStateCommand)),
            (MessageType.RunCommand, Payload(first, MessageType.RunCommand)),
            (MessageType.RunCompletion, new Gen.RunCompletionNotificationMessage
            {
                CompletionId = 1,
                Value = new Gen.Value { Content = ByteString.CopyFromUtf8(RunResult(first)) }
            }.ToByteArray())
        ]);

        Assert.DoesNotContain(replay, f => f.Type == MessageType.ProposeRunCompletion);
        Assert.Equal("""{"item1":42,"item2":null}""", Output(replay));
    }

    private static string StateWritten(List<(MessageType Type, byte[] Payload)> frames)
    {
        return Gen.SetStateCommandMessage.Parser.ParseFrom(Payload(frames, MessageType.SetStateCommand))
            .Value.Content.ToStringUtf8();
    }

    private static string RunResult(List<(MessageType Type, byte[] Payload)> frames)
    {
        return Gen.ProposeRunCompletionMessage.Parser.ParseFrom(Payload(frames, MessageType.ProposeRunCompletion))
            .Value.ToStringUtf8();
    }

    private static string Output(List<(MessageType Type, byte[] Payload)> frames)
    {
        return Gen.OutputCommandMessage.Parser.ParseFrom(Payload(frames, MessageType.OutputCommand))
            .Value.Content.ToStringUtf8();
    }

    private static byte[] Payload(List<(MessageType Type, byte[] Payload)> frames, MessageType type)
    {
        return Assert.Single(frames, f => f.Type == type).Payload;
    }

    private static Task<List<(MessageType Type, byte[] Payload)>> InvokeAsync(
        string handlerName, params (string Key, string Json)[] state)
    {
        return InvokeAsync(handlerName, [], state);
    }

    private static async Task<List<(MessageType Type, byte[] Payload)>> InvokeAsync(
        string handlerName, (MessageType Type, byte[] Payload)[] journal, params (string Key, string Json)[] state)
    {
        var start = new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("stored-values"),
            DebugId = "stored-values",
            KnownEntries = 1 + (uint)journal.Length,
            Key = "k",
            RandomSeed = 1
        };
        foreach (var (key, json) in state)
            start.StateMap.Add(new Gen.StartMessage.Types.StateEntry
            {
                Key = ByteString.CopyFromUtf8(key),
                Value = ByteString.CopyFromUtf8(json)
            });

        var request = new MemoryStream();
        WriteFrame(request, MessageType.Start, start.ToByteArray());
        WriteFrame(request, MessageType.InputCommand,
            new Gen.InputCommandMessage { Value = new Gen.Value() }.ToByteArray());
        foreach (var (type, payload) in journal)
            WriteFrame(request, type, payload);
        request.Position = 0;

        var response = new MemoryStream();
        var service = ServiceDefinitionRegistry.TryGet(typeof(StoredValuesObject))!;
        await new InvocationHandler().HandleAsync(
            PipeReader.Create(request),
            PipeWriter.Create(response),
            service,
            service.Handlers.First(h => h.Name == handlerName),
            new Services(),
            ServiceProtocolVersion.V6,
            CancellationToken.None);

        return ReadFrames(response.ToArray());
    }

    private static void WriteFrame(MemoryStream stream, MessageType type, byte[] payload)
    {
        Span<byte> header = stackalloc byte[MessageHeader.Size];
        MessageHeader.Create(type, MessageFlags.None, (uint)payload.Length).Write(header);
        stream.Write(header);
        stream.Write(payload);
    }

    private static List<(MessageType Type, byte[] Payload)> ReadFrames(byte[] data)
    {
        var frames = new List<(MessageType, byte[])>();
        for (var offset = 0; offset < data.Length;)
        {
            var header = MessageHeader.Read(data.AsSpan(offset, MessageHeader.Size));
            offset += MessageHeader.Size;
            frames.Add((header.Type, data[offset..(offset + (int)header.Length)]));
            offset += (int)header.Length;
        }

        return frames;
    }

    private sealed class Services : IServiceProvider
    {
        public object GetService(Type serviceType)
        {
            return new StoredValuesObject();
        }
    }
}
