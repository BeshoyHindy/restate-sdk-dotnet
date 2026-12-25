using System.IO.Pipelines;
using Google.Protobuf;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Testing;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.StateMachine;

/// <summary>Runs closures that return a ValueTask which is not complete yet when the closure returns.</summary>
[Service(Name = "RunValueTask")]
public class RunValueTaskService
{
    [Handler]
    public async Task<string> Write(Context ctx)
    {
        await ctx.Run("write", () => FailLaterAsync());
        return "written";
    }

    [Handler]
    public async Task<string> WriteWithRetryPolicy(Context ctx)
    {
        await ctx.Run("write", () => FailLaterAsync(), RetryPolicy.Default);
        return "written";
    }

    [Handler]
    public async Task<string> Count(Context ctx)
    {
        var count = await ctx.Run("count", () => CountLaterAsync());
        return $"{count}";
    }

    [Handler]
    public async Task<string> CountWithRetryPolicy(Context ctx)
    {
        var count = await ctx.Run("count", () => CountLaterAsync(), RetryPolicy.Default);
        return $"{count}";
    }

    internal static async ValueTask FailLaterAsync()
    {
        await Task.Yield();
        throw new TerminalException("disk full");
    }

    internal static async ValueTask<int> CountLaterAsync()
    {
        await Task.Yield();
        return 7;
    }
}

public class RunValueTaskTests
{
    [Theory]
    [InlineData("Write")]
    [InlineData("WriteWithRetryPolicy")]
    public async Task ValueTaskThatFailsLater_FailsTheRun(string handlerName)
    {
        var (run, output) = await InvokeAsync(handlerName);

        Assert.Equal("disk full", run.Failure?.Message);
        Assert.Equal("disk full", output.Failure?.Message);
    }

    [Theory]
    [InlineData("Count")]
    [InlineData("CountWithRetryPolicy")]
    public async Task ValueTaskWithAResult_StoresTheResult(string handlerName)
    {
        var (run, output) = await InvokeAsync(handlerName);

        Assert.Equal("7", run.Value.ToStringUtf8());
        Assert.Equal("\"7\"", output.Value.Content.ToStringUtf8());
    }

    [Fact]
    public async Task MockContext_AwaitsTheValueTask()
    {
        var ctx = new MockContext();

        await Assert.ThrowsAsync<TerminalException>(async () =>
            await ctx.Run("write", () => RunValueTaskService.FailLaterAsync()));
    }

    // The next four tests check mainly that each shape of closure compiles and gives its value: without
    // the priorities on the overloads, async lambdas and closures that only throw are ambiguous.

    [Fact]
    public async Task Context_AcceptsEveryClosure()
    {
        Context ctx = new MockContext();

        await ctx.Run("task", () => Task.CompletedTask);
        int fromTask = await ctx.Run("task of T", () => Task.FromResult(1));
        await ctx.Run("value task", () => ValueTask.CompletedTask);
        int fromValueTask = await ctx.Run("value task of T", () => ValueTask.FromResult(2));
        await ctx.Run("async lambda", async () => await Task.Yield());
        int fromAsyncLambda = await ctx.Run("async lambda of T", async () => await Task.FromResult(3));
        int fromValue = await ctx.Run("value", () => 4);
        int fromMethod = await ctx.Run("method", RunValueTaskService.CountLaterAsync);
        await Assert.ThrowsAsync<TerminalException>(async () =>
            await ctx.Run("throw", () => throw new TerminalException("no")));

        Assert.Equal([1, 2, 3, 4, 7], [fromTask, fromValueTask, fromAsyncLambda, fromValue, fromMethod]);
    }

    [Fact]
    public async Task Context_AcceptsEveryClosureWithARetryPolicy()
    {
        Context ctx = new MockContext();

        await ctx.Run("task", () => Task.CompletedTask, RetryPolicy.Default);
        int fromTask = await ctx.Run("task of T", () => Task.FromResult(1), RetryPolicy.Default);
        await ctx.Run("value task", () => ValueTask.CompletedTask, RetryPolicy.Default);
        int fromValueTask = await ctx.Run("value task of T", () => ValueTask.FromResult(2), RetryPolicy.Default);
        await ctx.Run("async lambda", async () => await Task.Yield(), RetryPolicy.Default);
        int fromAsyncLambda = await ctx.Run("async lambda of T", async () => await Task.FromResult(3), RetryPolicy.Default);
        int fromValue = await ctx.Run("value", () => 4, RetryPolicy.Default);
        int fromMethod = await ctx.Run("method", RunValueTaskService.CountLaterAsync, RetryPolicy.Default);
        await Assert.ThrowsAsync<TerminalException>(async () =>
            await ctx.Run("throw", () => throw new TerminalException("no"), RetryPolicy.Default));

        Assert.Equal([1, 2, 3, 4, 7], [fromTask, fromValueTask, fromAsyncLambda, fromValue, fromMethod]);
    }

    [Fact]
    public async Task IContext_AcceptsEveryClosure()
    {
        IContext ctx = new MockContext();

        await ctx.Run("task", () => Task.CompletedTask);
        int fromTask = await ctx.Run("task of T", () => Task.FromResult(1));
        await ctx.Run("value task", () => ValueTask.CompletedTask);
        int fromValueTask = await ctx.Run("value task of T", () => ValueTask.FromResult(2));
        await ctx.Run("async lambda", async () => await Task.Yield());
        int fromAsyncLambda = await ctx.Run("async lambda of T", async () => await Task.FromResult(3));
        int fromValue = await ctx.Run("value", () => 4);
        int fromMethod = await ctx.Run("method", RunValueTaskService.CountLaterAsync);
        await Assert.ThrowsAsync<TerminalException>(async () =>
            await ctx.Run("throw", () => throw new TerminalException("no")));

        Assert.Equal([1, 2, 3, 4, 7], [fromTask, fromValueTask, fromAsyncLambda, fromValue, fromMethod]);
    }

    [Fact]
    public async Task IContext_AcceptsEveryClosureWithARetryPolicy()
    {
        IContext ctx = new MockContext();

        await ctx.Run("task", () => Task.CompletedTask, RetryPolicy.Default);
        int fromTask = await ctx.Run("task of T", () => Task.FromResult(1), RetryPolicy.Default);
        await ctx.Run("value task", () => ValueTask.CompletedTask, RetryPolicy.Default);
        int fromValueTask = await ctx.Run("value task of T", () => ValueTask.FromResult(2), RetryPolicy.Default);
        await ctx.Run("async lambda", async () => await Task.Yield(), RetryPolicy.Default);
        int fromAsyncLambda = await ctx.Run("async lambda of T", async () => await Task.FromResult(3), RetryPolicy.Default);
        int fromValue = await ctx.Run("value", () => 4, RetryPolicy.Default);
        int fromMethod = await ctx.Run("method", RunValueTaskService.CountLaterAsync, RetryPolicy.Default);
        await Assert.ThrowsAsync<TerminalException>(async () =>
            await ctx.Run("throw", () => throw new TerminalException("no"), RetryPolicy.Default));

        Assert.Equal([1, 2, 3, 4, 7], [fromTask, fromValueTask, fromAsyncLambda, fromValue, fromMethod]);
    }

    private static async Task<(Gen.ProposeRunCompletionMessage Run, Gen.OutputCommandMessage Output)> InvokeAsync(
        string handlerName)
    {
        var request = new MemoryStream();
        WriteFrame(request, MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("run-value-task"),
            DebugId = "run-value-task",
            KnownEntries = 1
        });
        WriteFrame(request, MessageType.InputCommand, new Gen.InputCommandMessage { Value = new Gen.Value() });
        request.Position = 0;

        var response = new MemoryStream();
        var service = ServiceDefinitionRegistry.TryGet(typeof(RunValueTaskService))!;
        await new InvocationHandler().HandleAsync(
            PipeReader.Create(request),
            PipeWriter.Create(response),
            service,
            service.Handlers.First(h => h.Name == handlerName),
            new Services(),
            ServiceProtocolVersion.V6,
            CancellationToken.None);

        var run = new Gen.ProposeRunCompletionMessage();
        var output = new Gen.OutputCommandMessage();
        var data = response.ToArray();
        for (var offset = 0; offset < data.Length;)
        {
            var header = MessageHeader.Read(data.AsSpan(offset, MessageHeader.Size));
            var payload = data.AsSpan(offset + MessageHeader.Size, (int)header.Length);
            if (header.Type == MessageType.ProposeRunCompletion)
                run.MergeFrom(payload);
            else if (header.Type == MessageType.OutputCommand)
                output.MergeFrom(payload);
            offset += MessageHeader.Size + (int)header.Length;
        }

        return (run, output);
    }

    private static void WriteFrame(MemoryStream stream, MessageType type, IMessage message)
    {
        var payload = message.ToByteArray();
        Span<byte> header = stackalloc byte[MessageHeader.Size];
        MessageHeader.Create(type, MessageFlags.None, (uint)payload.Length).Write(header);
        stream.Write(header);
        stream.Write(payload);
    }

    private sealed class Services : IServiceProvider
    {
        public object GetService(Type serviceType)
        {
            return new RunValueTaskService();
        }
    }
}
