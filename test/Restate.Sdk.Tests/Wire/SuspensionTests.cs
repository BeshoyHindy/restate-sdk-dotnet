using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     A wait that cannot end in this attempt throws through the handler, so its catch and finally
///     blocks run. Nothing they do may reach the journal or decide how the invocation ends.
/// </summary>
public class SuspensionTests(WireHost host) : IClassFixture<WireHost>
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly List<string> _ran = [];

    private string Ran => string.Join(" ", _ran);

    [Fact]
    public async Task Lambda_RunInFinally_ExecutesOnceTheWorkIsDone()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await Step(ctx, "lock");
            try
            {
                await ctx.Sleep(Hour);
                await Step(ctx, "work");
            }
            finally
            {
                await Step(ctx, "unlock");
            }

            return "done";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("lock", Ran);
        journal.FinishSleep();

        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("lock work unlock", Ran);
    }

    [Fact]
    public async Task Kestrel_RequestEndsDuringTheWait_RunInFinallyExecutesOnceTheWorkIsDone()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Sleep(Hour);
                await Step(ctx, "work");
            }
            finally
            {
                await Step(ctx, "unlock");
            }

            return "done";
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.SleepCommand);
            attempt.CloseRequest();
            Assert.Equal("suspended", await attempt.FinishAsync());
        }

        journal.FinishSleep();

        Assert.Equal("output \"done\"", await host.AttemptAsync(journal));
        Assert.Equal("work unlock", Ran);
    }

    [Fact]
    public async Task Lambda_StateClearedInFinally_DoesNotBlockTheNextAttempt()
    {
        var journal = WireHost.KeyedInvocation(async ctx =>
        {
            ctx.Set(new StateKey<string>("status"), "busy");
            try
            {
                await ctx.Sleep(Hour);
                await Step(ctx, "work");
            }
            finally
            {
                ctx.Clear("status");
            }

            return "done";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("SetState Sleep Run(work) ClearState Output", journal.Commands);
    }

    [Fact]
    public async Task Lambda_CatchAllWithAFallback_DoesNotEndTheInvocation()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await ctx.Call<string>("Other", "Handle", (object?)1);
            }
            catch (Exception)
            {
                return "fallback";
            }
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishCall("answer");

        Assert.Equal("output \"answer\"", await host.LambdaAttemptAsync(journal));
    }

    [Fact]
    public async Task Lambda_CatchAllThatThrowsTerminal_DoesNotFailTheInvocation()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Sleep(Hour);
                return "slept";
            }
            catch (Exception ex)
            {
                throw new TerminalException("Wrapped: " + ex.Message);
            }
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
    }

    [Fact]
    public async Task Lambda_CatchAllThatCompensates_DoesNotCompensate()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await Step(ctx, "reserve");
            try
            {
                await ctx.Call<string>("Payment", "Charge", (object?)1);
            }
            catch (Exception)
            {
                await Step(ctx, "release");
                throw;
            }

            return "done";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishCall("charged");

        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("reserve", Ran);
    }

    [Theory]
    [InlineData("All")]
    [InlineData("Any")]
    [InlineData("AllSettled")]
    [InlineData("Race")]
    [InlineData("WaitAll")]
    [InlineData("Future")]
    [InlineData("Timer")]
    [InlineData("Awakeable")]
    [InlineData("AwakeableValue")]
    [InlineData("Signal")]
    [InlineData("Send")]
    [InlineData("Attach")]
    [InlineData("GetOutput")]
    public async Task Lambda_CatchAllAroundAnyWait_DoesNotEndTheInvocation(string wait)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await WaitFor(ctx, wait);
            }
            catch (Exception)
            {
                await Step(ctx, "cleanup");
            }

            return "fallback";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Empty(_ran);
    }

    [Theory]
    [InlineData("Run")]
    [InlineData("RunAsync")]
    [InlineData("Timer")]
    [InlineData("CallFuture")]
    [InlineData("Awakeable")]
    [InlineData("Signal")]
    [InlineData("Send")]
    [InlineData("ResolveAwakeable")]
    public async Task Lambda_OperationInFinally_WritesNothing(string operation)
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Sleep(Hour);
            }
            finally
            {
                await Start(ctx, operation);
            }

            return "done";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Sleep", journal.Commands);
        Assert.Empty(_ran);
    }

    [Fact]
    public async Task Lambda_FutureNobodyAwaits_DoesNotSuspendTheInvocation()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.CallFuture<string>("Other", "Handle", (object?)1);
            _ = ctx.Awakeable<string>();
            await Step(ctx, "work");
            return "done";
        });

        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("work", Ran);
    }

    [Fact]
    public async Task Lambda_CallsStartedBeforeTheFirstIsAwaited_AllStart()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var first = ctx.Call<string>("Other", "First", (object?)1);
            var second = ctx.Call<string>("Other", "Second", (object?)1);
            await Step(ctx, "work");
            return await first + await second;
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Call Call Run(work)", journal.Commands);
    }

    [Fact]
    public async Task Lambda_TimeoutInsideARun_IsRetried()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var awakeable = ctx.Awakeable<string>();
            await ctx.Run("send-id", async Task<int> () =>
            {
                await Task.Yield();
                throw new TaskCanceledException("The request timed out.");
            });
            return await awakeable.Value;
        });

        // Suspending would wait for an awakeable whose id nobody has.
        Assert.Equal("error 500", await host.LambdaAttemptAsync(journal));
    }

    [Fact]
    public async Task MismatchFollowedByCleanup_IsReportedAsAMismatch()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Sleep(Hour);
            }
            finally
            {
                await Step(ctx, "cleanup");
            }

            return "done";
        });
        journal.Add(MessageType.RunCommand, new Gen.RunCommandMessage { Name = "removed", ResultCompletionId = 1 });

        Assert.Equal("error 570", await host.AttemptAsync(journal));
        Assert.Empty(_ran);
    }

    private async ValueTask Step(Context ctx, string name)
    {
        await ctx.Run(name, () =>
        {
            _ran.Add(name);
            return 0;
        });
    }

    private static async Task WaitFor(Context ctx, string wait)
    {
        var call = ctx.CallFuture<string>("Other", "Handle", (object?)1);
        switch (wait)
        {
            case "All":
                await ctx.All(call);
                break;
            case "Any":
                await ctx.Any(call);
                break;
            case "AllSettled":
                await ctx.AllSettled(call);
                break;
            case "Race":
                await ctx.Race(call);
                break;
            case "WaitAll":
                await foreach (var _ in ctx.WaitAll(call))
                {
                }

                break;
            case "Future":
                await call.GetResult();
                break;
            case "Timer":
                await ctx.Timer(Hour).GetResult();
                break;
            case "Awakeable":
                await ctx.Awakeable<string>().GetResult();
                break;
            case "AwakeableValue":
                await ctx.Awakeable<string>().Value;
                break;
            case "Signal":
                await ctx.Signal<string>("approved").GetResult();
                break;
            case "Send":
                await ctx.Send("Other", "Handle", 1);
                break;
            case "Attach":
                await ctx.Attach<string>("inv_other");
                break;
            case "GetOutput":
                await ctx.GetOutput<string>("inv_other");
                break;
        }
    }

    private async Task Start(Context ctx, string operation)
    {
        switch (operation)
        {
            case "Run":
                await Step(ctx, "cleanup");
                break;
            case "RunAsync":
                ctx.RunAsync("cleanup", () =>
                {
                    _ran.Add("cleanup");
                    return Task.FromResult(0);
                });
                break;
            case "Timer":
                ctx.Timer(Hour);
                break;
            case "CallFuture":
                ctx.CallFuture<string>("Other", "Handle", (object?)1);
                break;
            case "Awakeable":
                ctx.Awakeable<string>();
                break;
            case "Signal":
                ctx.Signal<string>("approved");
                break;
            case "Send":
                await ctx.Send("Other", "Handle", 1);
                break;
            case "ResolveAwakeable":
                ctx.ResolveAwakeable("id", 1);
                break;
        }
    }
}
