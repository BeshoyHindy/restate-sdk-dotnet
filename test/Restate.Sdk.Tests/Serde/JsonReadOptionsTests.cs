using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Journal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.Serde;
using Restate.Sdk.Internal.StateMachine;

namespace Restate.Sdk.Tests.Serde;

/// <summary>The JSON options for reading count for every value that the SDK reads back, and one value is all it reads.</summary>
public sealed class JsonReadOptionsTests
{
    private static readonly JsonSerializerOptions Lenient = RestateJson.Build(new JsonSerializerOptions
    {
        MaxDepth = 200,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    });

    private static readonly JsonSerializerOptions Default = RestateJson.Build(new JsonSerializerOptions());

    /// <summary>How the SDK reads state and results, awakeables, and the futures of calls.</summary>
    public static TheoryData<string> Readers() => new() { "machine", "serde", "future", "lazy future" };

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task OptionsForReading_AreUsed(string reader)
    {
        Assert.Equal(JsonValueKind.Array, (await Read<JsonElement>(reader, Nested(100), Lenient)).ValueKind);
        Assert.Equal(2, (await Read<int[]>(reader, "[1,2,]", Lenient)).Length);
        Assert.Equal(1, await Read<int>(reader, "/* one */ 1 // end", Lenient));
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task WithoutTheOptions_TheSameValuesFail(string reader)
    {
        await Assert.ThrowsAnyAsync<JsonException>(() => Read<JsonElement>(reader, Nested(100), Default));
        await Assert.ThrowsAnyAsync<JsonException>(() => Read<int[]>(reader, "[1,2,]", Default));
        await Assert.ThrowsAnyAsync<JsonException>(() => Read<int>(reader, "/* one */ 1", Default));
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task TextAfterTheValue_Fails(string reader)
    {
        foreach (var options in new[] { Default, Lenient, new JsonSerializerOptions(Default) { MaxDepth = 4 } })
        {
            await Assert.ThrowsAnyAsync<JsonException>(() => Read<int>(reader, "42 garbage", options));
            await Assert.ThrowsAnyAsync<JsonException>(() => Read<int[]>(reader, "[1][2]", options));
            Assert.Equal(42, await Read<int>(reader, " 42 \r\n\t", options));
        }
    }

    /// <summary>
    ///     A <see cref="JsonElement" /> is written without a check of its depth. So an app that set a low limit
    ///     may have stored a value that is deeper, and earlier versions could read it.
    /// </summary>
    [Theory]
    [MemberData(nameof(Readers))]
    public async Task StoredValueDeeperThanALowLimit_IsStillRead(string reader)
    {
        var options = new JsonSerializerOptions(Default) { MaxDepth = 4 };
        using var machine = Machine(options);
        var stored = Encoding.UTF8.GetString(
            machine.SerializeObject(JsonDocument.Parse(Nested(10)).RootElement).Span);

        Assert.Equal(Nested(10), stored);
        Assert.Equal(JsonValueKind.Array, (await Read<JsonElement>(reader, stored, options)).ValueKind);
    }

    [Fact]
    public void ReadingANumber_AllocatesNothing()
    {
        using var machine = Machine(Default);
        var json = "42"u8.ToArray();
        machine.Deserialize<int>(json);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            machine.Deserialize<int>(json);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Serde_ReadsAValueThatIsSplit()
    {
        var first = new Segment("[1,"u8.ToArray());
        var last = first.Append("2]"u8.ToArray());

        Assert.Equal([1, 2], new JsonSerde<int[]>(Default).Deserialize(
            new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length)));
    }

    private static string Nested(int depth) => new string('[', depth) + new string(']', depth);

    private static async Task<T> Read<T>(string reader, string json, JsonSerializerOptions options)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        switch (reader)
        {
            case "machine":
                using (var machine = Machine(options))
                    return machine.Deserialize<T>(bytes);
            case "serde":
                return new JsonSerde<T>(options).Deserialize(new ReadOnlySequence<byte>(bytes));
        }

        var completion = new TaskCompletionSource<CompletionResult>();
        completion.SetResult(CompletionResult.Success(bytes));
        return await (reader == "future"
            ? new DurableFuture<T>(completion, options).GetResult()
            : new LazyNotificationFuture<T>(ValueTask.FromResult(completion), options).GetResult());
    }

    private static InvocationStateMachine Machine(JsonSerializerOptions options)
    {
        return new InvocationStateMachine(
            new ProtocolReader(PipeReader.Create(Stream.Null)), new ProtocolWriter(PipeWriter.Create(Stream.Null)), options);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
