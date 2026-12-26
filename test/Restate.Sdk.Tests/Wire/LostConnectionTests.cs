using System.IO.Pipelines;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>What a handler sees after its connection to Restate is lost: the attempt ends, and nothing else.</summary>
public class LostConnectionTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public static TheoryData<string, string> Branches
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var combinator in new[] { "Any", "AllSettled", "WaitAll" })
                foreach (var branch in new[] { "open call", "call after the loss", "stopped step", "finished step" })
                    data.Add(combinator, branch);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Branches))]
    public async Task LostConnection_IsNoFailedBranch(string combinator, string branch)
    {
        var seen = "";
        await LoseConnectionAsync(async (ctx, waiting, lost) =>
        {
            if (branch == "call after the loss")
            {
                waiting.SetResult();
                await lost;
            }

            IDurableFuture<string> future = branch switch
            {
                "stopped step" => ctx.RunAsync("work", async () =>
                {
                    waiting.SetResult();
                    await Task.Delay(Timeout.Infinite, ctx.Aborted);
                    return "done";
                }),
                "finished step" => ctx.RunAsync("work", async () =>
                {
                    waiting.SetResult();
                    await lost;
                    return "done";
                }),
                _ => ctx.CallFuture<string>("Greeter", "Greet", (object?)"Ada")
            };
            if (branch == "open call")
                waiting.SetResult();

            try
            {
                seen = combinator switch
                {
                    "Any" => await ctx.Any(future),
                    "AllSettled" => Describe((await ctx.AllSettled(future))[0].Error),
                    _ => await WaitAllAsync(ctx, future)
                };
            }
            catch (AggregateException failed)
            {
                seen = Describe(failed.InnerExceptions[0]);
            }
        });

        Assert.Equal("", seen);
    }

    /// <summary>A replayed operation sends nothing, so only its wait can notice that the connection is gone.</summary>
    [Theory]
    [InlineData("sleep")]
    [InlineData("call")]
    public async Task WaitThatStartsAfterTheLoss_Ends(string wait)
    {
        await LoseConnectionAsync(async (ctx, waiting, lost) =>
        {
            waiting.SetResult();
            await lost;
            if (wait == "sleep")
                await ctx.Sleep(TimeSpan.FromHours(1));
            else
                await ctx.Call<string>("Greeter", "Greet", (object?)"Ada");
        }, journal =>
        {
            if (wait == "sleep")
                journal.Add(MessageType.SleepCommand, new Gen.SleepCommandMessage { ResultCompletionId = 1, WakeUpTime = 1 });
            else
                journal.Add(MessageType.CallCommand, new Gen.CallCommandMessage
                {
                    ServiceName = "Greeter",
                    HandlerName = "Greet",
                    Parameter = Google.Protobuf.ByteString.CopyFromUtf8("\"Ada\""),
                    InvocationIdNotificationIdx = 1,
                    ResultCompletionId = 2
                });
        });
    }

    private static async Task<string> WaitAllAsync(Context ctx, IDurableFuture future)
    {
        var seen = "";
        await foreach (var (_, error) in ctx.WaitAll(future))
            seen += Describe(error);
        return seen;
    }

    private static string Describe(Exception? error)
    {
        return error is null ? "succeeded" : "failed with " + error.GetType().Name;
    }

    /// <summary>
    ///     Runs one attempt and aborts its request once the handler says so. Checks that the handler ends.
    ///     The handler learns through <c>lost</c> that the SDK has stopped reading.
    /// </summary>
    private static async Task LoseConnectionAsync(Func<Context, TaskCompletionSource, Task, Task> body,
        Action<ServerJournal>? prepare = null)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = WireHost.Invocation(async ctx =>
        {
            await body(ctx, waiting, lost.Task);
            return "";
        });
        prepare?.Invoke(journal);

        var request = new Pipe();
        var response = new Pipe();
        using var connection = new CancellationTokenSource();
        await request.Writer.WriteAsync(journal.BeginAttempt());
        var service = ServiceDefinitionRegistry.TryGet(typeof(ScriptedService))!;
        var attempt = new InvocationHandler().HandleAsync(request.Reader, response.Writer, service,
            service.Handlers.Single(), new Services(), ServiceProtocolVersion.V7, connection.Token);

        await waiting.Task.WaitAsync(Patience);
        await connection.CancelAsync();
        await Task.Delay(50);
        lost.SetResult();

        await attempt.WaitAsync(Patience);
    }

    private sealed class Services : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            return serviceType == typeof(ScriptedService) ? new ScriptedService() : null;
        }
    }
}
