using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>Restate has the command of a step, and what the handler wrote before it, when the step starts.</summary>
public class RunStartTests(WireHost host) : IClassFixture<WireHost>
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData("price", "price")]
    [InlineData("first", "second")]
    public async Task StepsThatEndInReverseOrder_KeepTheirOwnResults(string first, string second)
    {
        var seen = new List<string>();
        var journal = WireHost.Invocation(async ctx =>
        {
            var fastEnded = NewSignal();
            var slow = ctx.Run(first, async () =>
            {
                await fastEnded.Task;
                return "slow";
            });
            var fast = await ctx.Run(second, () => "fast");
            fastEnded.SetResult();
            seen.Add($"{await slow} {fast}");
            await ctx.Sleep(Hour);
            return seen[^1];
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal("output \"slow fast\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal(["slow fast", "slow fast"], seen);
        Assert.Equal($"Run({first}) Run({second}) Sleep Output", journal.Commands);
    }

    [Fact]
    public async Task StepsThatEndAtTheSameMoment_KeepTheirOwnResults()
    {
        for (var i = 0; i < 100; i++)
        {
            var journal = WireHost.Invocation(async ctx =>
            {
                var go = NewSignal();
                var steps = Enumerable.Range(0, 8).Select(step => ctx.Run($"step-{step}", async () =>
                {
                    await go.Task;
                    return new string((char)('a' + step), 2000);
                })).ToArray();
                go.SetResult();
                var results = "";
                foreach (var step in steps)
                    results += string.Concat((await step).Distinct());
                await ctx.Sleep(Hour);
                return results;
            });

            Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
            journal.FinishSleep();
            Assert.Equal("output \"abcdefgh\"", await host.LambdaAttemptAsync(journal));
        }
    }

    [Fact]
    public async Task StepAwaitedAfterACall_ReplaysWithBothResults()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var called = NewSignal();
            var step = ctx.Run("step", async () =>
            {
                await called.Task;
                return "step";
            });
            var call = await ctx.Call<string>("Other", "Handle", (object?)1);
            called.SetResult();
            var both = $"{await step} {call}";
            await ctx.Sleep(Hour);
            return both;
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.CallCommand);
            attempt.Send(journal.FinishCall("call"));
            await attempt.UntilAsync(MessageType.SleepCommand);
            attempt.CloseRequest();
            Assert.Equal("suspended", await attempt.FinishAsync());
        }

        journal.FinishSleep();
        Assert.Equal("output \"step call\"", await host.AttemptAsync(journal));
    }

    public static TheoryData<string, int> Transports
    {
        get
        {
            var all = new TheoryData<string, int>();
            foreach (var transport in new[] { "Lambda", "HTTP/2", "HTTP/1.1" })
                foreach (var version in new[] { 5, 6, 7 })
                    all.Add(transport, version);
            return all;
        }
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task StepThatFailsOnceBeforeAStepInFinally_Completes(string transport, int version)
    {
        var tries = 0;
        var released = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Sleep(Hour);
            try
            {
                return await ctx.Run("work", async () =>
                {
                    await Task.Yield();
                    return ++tries > 1 ? "done" : throw new HttpRequestException("Not now.");
                });
            }
            finally
            {
                await ctx.Run("release", () => ++released);
            }
        });
        journal.Version = version;
        var http1 = transport == "HTTP/1.1" ? await StartHttp1Async() : null;

        Assert.Equal("suspended", await AttemptAsync());
        journal.FinishSleep();
        Assert.Equal("error 500", await AttemptAsync());
        Assert.Equal("Sleep Run(work) Run(release)", journal.Commands);
        Assert.Equal("output \"done\"", await AttemptAsync());

        Assert.Equal("Sleep Run(work) Run(release) Output", journal.Commands);
        Assert.Equal((2, 1), (tries, released));
        if (http1 is not null)
            await http1.DisposeAsync();

        Task<string> AttemptAsync()
        {
            return transport == "Lambda" ? host.LambdaAttemptAsync(journal) : (http1 ?? host).AttemptAsync(journal);
        }
    }

    [Fact]
    public async Task StepThatFailsOnceBeforeAStateChangeInFinally_Completes()
    {
        var tries = 0;
        var journal = WireHost.KeyedInvocation(async ctx =>
        {
            try
            {
                return await ctx.Run("work", () => ++tries > 1 ? "done" : throw new HttpRequestException("Not now."));
            }
            finally
            {
                ctx.Set(new StateKey<int>("tries"), tries);
            }
        });

        Assert.Equal("error 500", await host.LambdaAttemptAsync(journal));
        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Run(work) SetState Output", journal.Commands);
    }

    /// <summary>The handler goes on from the failure of a step, in every attempt in which the step fails.</summary>
    [Fact]
    public async Task StepWhoseFailureIsCaught_ReplaysToTheFallback()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            string page;
            try
            {
                page = await ctx.Run<string>("primary", () => throw new HttpRequestException("Not now."));
            }
            catch (HttpRequestException)
            {
                page = await ctx.Run("fallback", () => "fallback");
            }

            await ctx.Sleep(Hour);
            return page;
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Sleep", journal.WaitsFor);
        journal.FinishSleep();
        Assert.Equal("output \"fallback\"", await host.LambdaAttemptAsync(journal));
    }

    public static TheoryData<string> Overloads => ["value", "void", "synchronous", "with context", "with policy"];

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task WhatTheHandlerWroteBefore_IsSentWhenTheStepStarts(string overload)
    {
        var mayEnd = NewSignal();
        var journal = WireHost.KeyedInvocation(async ctx =>
        {
            ctx.Set(new StateKey<int>("count"), 1);
            ctx.ResolveAwakeable("sign_1abc", "v");
            await StepAsync(ctx, overload, () => mayEnd.Task);
            return "done";
        });

        using var attempt = await host.OpenAsync(journal).WaitAsync(Patience);
        await attempt.UntilAsync(MessageType.SetStateCommand).WaitAsync(Patience);
        await attempt.UntilAsync(MessageType.CompleteAwakeableCommand).WaitAsync(Patience);
        await attempt.UntilAsync(MessageType.RunCommand).WaitAsync(Patience);
        Assert.False(journal.HasRunResult);

        mayEnd.SetResult();
        Assert.Equal("output \"done\"", await attempt.FinishAsync());
    }

    /// <summary>What another branch or the handler itself writes after the start of a step does not wait for its end.</summary>
    [Theory]
    [InlineData("before the await")]
    [InlineData("during the await")]
    public async Task CommandWrittenAfterAStepStarted_IsSentWhileTheStepExecutes(string when)
    {
        var mayEnd = NewSignal();
        var awaiting = NewSignal();
        var journal = WireHost.KeyedInvocation(async ctx =>
        {
            var step = ctx.Run("slow", async () =>
            {
                await mayEnd.Task;
                return 1;
            });
            if (when == "before the await")
            {
                ctx.Set(new StateKey<int>("count"), 1);
                await step;
            }
            else
            {
                var branch = Task.Run(async () =>
                {
                    await awaiting.Task;
                    await Task.Delay(50); // Time for the handler to wait.
                    ctx.Set(new StateKey<int>("count"), 1);
                });
                var waiting = step.AsTask();
                awaiting.SetResult();
                await waiting;
                await branch;
            }

            return "done";
        });

        using var attempt = await host.OpenAsync(journal).WaitAsync(Patience);
        await attempt.UntilAsync(MessageType.RunCommand).WaitAsync(Patience);
        await attempt.UntilAsync(MessageType.SetStateCommand).WaitAsync(Patience);
        Assert.False(journal.HasRunResult);

        mayEnd.SetResult();
        Assert.Equal("output \"done\"", await attempt.FinishAsync());
    }

    /// <summary>The connection is lost between the command of the step and its result.</summary>
    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task ConnectionLostDuringTheStep_OnlyTheStepRunsAgain(string overload)
    {
        var tries = 0;
        var released = 0;
        var started = NewSignal();
        var ended = NewSignal();
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await StepAsync(ctx, overload, async () =>
                {
                    if (++tries > 1)
                        return;
                    started.SetResult();
                    await Task.Delay(Timeout.Infinite, ctx.Aborted);
                });
                return "done";
            }
            finally
            {
                try
                {
                    await ctx.Run("release", () => ++released);
                }
                finally
                {
                    ended.TrySetResult();
                }
            }
        });

        using (var attempt = await host.OpenAsync(journal).WaitAsync(Patience))
        {
            await attempt.UntilAsync(MessageType.RunCommand);
            await started.Task;
        }

        await ended.Task.WaitAsync(Patience);
        Assert.Equal(0, released);
        Assert.Equal("Run(step)", journal.Commands);

        Assert.Equal("output \"done\"", await host.AttemptAsync(journal));
        Assert.Equal("Run(step) Run(release) Output", journal.Commands);
        Assert.Equal((2, 1), (tries, released));
    }

    [Fact]
    public async Task Lambda_FunctionEndsDuringTheStep_TheStepInFinallyWaitsForTheWork()
    {
        var tries = 0;
        var released = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await ctx.Run("work", async run =>
                {
                    if (++tries == 1)
                        await Task.Delay(Timeout.Infinite, run.CancellationToken);
                    return "done";
                });
            }
            finally
            {
                await ctx.Run("release", () => ++released);
            }
        });

        Assert.Equal("error 500", await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)).WaitAsync(Patience));
        Assert.Equal(0, released);
        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal((2, 1), (tries, released));
    }

    /// <summary>
    ///     0.6.2 and older wrote the command of a step together with its result. A journal of theirs can end
    ///     after any entry, and goes on from there.
    /// </summary>
    [Fact]
    public async Task JournalOfAnOlderVersion_GoesOnFromEveryEntry()
    {
        (MessageType, Google.Protobuf.IMessage)[] entries =
        [
            Command("synchronous", 1), Result(1, "a"),
            Command("void", 2), Result(2, null),
            Command("fails", 3),
            (MessageType.RunCompletion, new Gen.NotificationTemplate
            {
                CompletionId = 3,
                Failure = new Gen.Failure { Code = 400, Message = "No." }
            }),
            Command("undo", 4), Result(4, "d"),
            (MessageType.SleepCommand, new Gen.SleepCommandMessage { ResultCompletionId = 5, WakeUpTime = 1 }),
            (MessageType.SleepCompletion, new Gen.NotificationTemplate { CompletionId = 5, Void = new Gen.Void() }),
            Command("with policy", 6), Result(6, "f")
        ];

        string[] steps = ["synchronous", "void", "fails", "undo", "with policy"];

        for (var count = 0; count <= entries.Length; count++)
        {
            var ran = new List<string>();
            var journal = WireHost.Invocation(async ctx =>
            {
                var result = await ctx.Run("synchronous", () => Ran("synchronous", "a"));
                await ctx.Run("void", async () =>
                {
                    await Task.Yield();
                    Ran("void", "");
                });
                try
                {
                    await ctx.Run<string>("fails", () => throw new TerminalException(Ran("fails", "No."), 400));
                }
                catch (TerminalException failure)
                {
                    result += failure.Message + await ctx.Run("undo", () => Ran("undo", "d"));
                }

                await ctx.Sleep(Hour);
                return result + await ctx.Run("with policy", () => Ran("with policy", "f"), RetryPolicy.FixedAttempts(2));

                string Ran(string name, string value)
                {
                    ran.Add(name);
                    return value;
                }
            });
            foreach (var (type, message) in entries.Take(count))
                journal.Add(type, message);

            if (await host.LambdaAttemptAsync(journal) == "suspended")
            {
                journal.FinishSleep();
                await host.LambdaAttemptAsync(journal);
            }

            Assert.Equal("output \"aNo.df\"", journal.Outcome);
            Assert.Equal("Run(synchronous) Run(void) Run(fails) Run(undo) Sleep Run(with policy) Output", journal.Commands);
            var stored = entries.Take(count).Count(entry => entry.Item1 == MessageType.RunCompletion);
            Assert.Equal(steps.Skip(stored), ran);
        }

        static (MessageType, Google.Protobuf.IMessage) Command(string name, uint id)
        {
            return (MessageType.RunCommand, new Gen.RunCommandMessage { Name = name, ResultCompletionId = id });
        }

        static (MessageType, Google.Protobuf.IMessage) Result(uint id, string? value)
        {
            return (MessageType.RunCompletion, new Gen.NotificationTemplate
            {
                CompletionId = id,
                Value = value is null ? new Gen.Value() : ServerJournal.Json(value)
            });
        }
    }

    // ------- A step beside a wait -------

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task Lambda_StepBesideAWait_RunsOnce(string overload)
    {
        var tries = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            var step = StepAsync(ctx, overload, async () =>
            {
                tries++;
                await Task.Delay(overload == "synchronous" ? 0 : 100);
            });
            await ctx.Sleep(Hour);
            await step;
            return "done";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.True(journal.HasRunResult);
        Assert.Equal("Run(step) Sleep", journal.Commands);
        journal.FinishSleep();
        Assert.Equal("output \"done\"", await host.LambdaAttemptAsync(journal));
        Assert.Equal(1, tries);
    }

    /// <summary>One branch of the handler waits for an awakeable and the other goes on from the step.</summary>
    [Fact]
    public async Task Lambda_BranchThatAwaitsAStep_GoesOnAtOnce()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            var approval = ctx.Awakeable<string>();
            var branch = BranchAsync();
            await approval.Value;
            return await branch;

            async Task<string> BranchAsync()
            {
                var work = await ctx.Run("work", async () =>
                {
                    await Task.Delay(100);
                    return "done";
                });
                return await ctx.Run($"use-{work}", () => work);
            }
        });

        for (var attempt = 0; attempt < 3 && !HasUsed(); attempt++)
        {
            Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
            if (!HasUsed())
                Assert.Contains("Run(work)", journal.WaitsFor, StringComparison.Ordinal);
        }

        Assert.Equal("Run(work) Run(use-done)", journal.Commands);

        bool HasUsed()
        {
            return journal.Commands.Contains("use-done", StringComparison.Ordinal);
        }
    }

    /// <summary>Nothing waits for the step, so its failure must not end the attempt.</summary>
    [Fact]
    public async Task Lambda_StepThatNobodyAwaitsFails_Suspends()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.Run("step", async () =>
            {
                await Task.Delay(100);
                throw new HttpRequestException("Not now.");
            });
            await ctx.Sleep(Hour);
            return "slept";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));
        Assert.Equal("Sleep", journal.WaitsFor);
        journal.FinishSleep();
        Assert.Equal("output \"slept\"", await host.LambdaAttemptAsync(journal));
    }

    /// <summary>The step cannot end before the wait inside it, so the suspension must not wait for the step.</summary>
    [Theory]
    [InlineData("Run", "awakeable")]
    [InlineData("Run", "call")]
    [InlineData("RunAsync", "awakeable")]
    [InlineData("RunAsync", "call")]
    public async Task StepThatAwaitsWhatStartedBeforeIt_Suspends(string method, string wait)
    {
        var waits = NewSignal();
        var journal = WireHost.Invocation(async ctx =>
        {
            var value = wait == "call" ? ctx.Call<string>("Other", "Handle", (object?)1) : ctx.Awakeable<string>().Value;
            return method == "Run"
                ? await ctx.Run("step", WaitAsync)
                : await ctx.RunAsync("step", WaitAsync).GetResult();

            async Task<string> WaitAsync()
            {
                waits.TrySetResult();
                return await value;
            }
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await waits.Task.WaitAsync(Patience);
            await Task.Delay(50); // Time to begin the wait.
            attempt.CloseRequest();
            Assert.Equal("suspended", await attempt.FinishAsync().WaitAsync(Patience));
        }

        if (wait == "call")
            journal.FinishCall("yes");
        else
            journal.ResolveAwakeable(17, "yes");
        Assert.Equal("output \"yes\"", await host.LambdaAttemptAsync(journal).WaitAsync(Patience));
    }

    [Fact]
    public async Task Lambda_FunctionEndsWhileAStepRunsBesideAWait_Suspends()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            _ = ctx.Run("step", () => new TaskCompletionSource().Task);
            await ctx.Sleep(Hour);
            return "slept";
        });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal, TimeSpan.FromSeconds(1)).WaitAsync(Patience));
        Assert.Equal("Sleep", journal.WaitsFor);
    }

    [Fact]
    public async Task HostStopsWhileAStepRunsBesideAWait_StoresTheResult()
    {
        var tries = 0;
        var mayEnd = NewSignal();
        var journal = WireHost.Invocation(async ctx =>
        {
            var step = ctx.Run("step", async () =>
            {
                tries++;
                await mayEnd.Task;
                return "done";
            });
            await ctx.Sleep(Hour);
            return await step;
        });
        var stopping = new WireHost();
        await stopping.InitializeAsync();

        using (var attempt = await stopping.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.SleepCommand);
            stopping.BeginStop();
            await Task.Delay(100); // Time for a wrong suspension.
            mayEnd.SetResult();
            Assert.Equal("suspended", await attempt.FinishAsync());
        }

        await stopping.DisposeAsync();
        Assert.Equal("Sleep", journal.WaitsFor);
        journal.FinishSleep();
        Assert.Equal("output \"done\"", await host.AttemptAsync(journal));
        Assert.Equal(1, tries);
    }

    // ------- Cancel -------

    [Theory]
    [InlineData("succeeds", "Run(step) Sleep Output")]
    [InlineData("fails for good", "Run(step) Run(fallback) Sleep Output")]
    [InlineData("fails", "Run(step) Run(fallback) Sleep Output")]
    public async Task CancelDuringTheStep_ReachesTheNextWait(string end, string commands)
    {
        var mayEnd = NewSignal();
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                await ctx.Run("step", async () =>
                {
                    await mayEnd.Task;
                    if (end != "succeeds")
                        throw end == "fails" ? new HttpRequestException("Not now.") : new TerminalException("No.", 400);
                });
            }
            catch (Exception failure) when (failure is HttpRequestException or TerminalException { Code: 400 })
            {
                await ctx.Run("fallback", () => 1);
            }

            await ctx.Sleep(Hour);
            return "slept";
        });

        using (var attempt = await host.OpenAsync(journal))
        {
            await attempt.UntilAsync(MessageType.RunCommand);
            attempt.Send(journal.Cancel());
            await Task.Delay(100); // The attempt has it before the step ends.
            mayEnd.SetResult();
            Assert.Equal("failed 409", await attempt.FinishAsync());
        }

        Assert.Equal(commands, journal.Commands);
        journal.RemoveOutput();
        Assert.Equal("failed 409", await host.LambdaAttemptAsync(journal));
        Assert.Equal(commands, journal.Commands);
    }

    private static TaskCompletionSource NewSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task StepAsync(Context ctx, string overload, Func<Task> action)
    {
        switch (overload)
        {
            case "value":
                await ctx.Run("step", ReturnAsync);
                break;
            case "void":
                await ctx.Run("step", action);
                break;
            case "synchronous":
                await ctx.Run("step", () =>
                {
                    action().GetAwaiter().GetResult();
                    return 1;
                });
                break;
            case "with context":
                await ctx.Run("step", _ => ReturnAsync());
                break;
            default:
                await ctx.Run("step", ReturnAsync, RetryPolicy.FixedAttempts(3));
                break;
        }

        async Task<int> ReturnAsync()
        {
            await action();
            return 1;
        }
    }

    private static async Task<WireHost> StartHttp1Async()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenAnyIP(0, listen => listen.Protocols = HttpProtocols.Http1));
        builder.Services.AddRestate(options => options.AddService<ScriptedService>());
        var app = builder.Build();
        app.MapRestate();
        var http1 = new WireHost(app) { Http = HttpVersion.Version11 };
        await http1.InitializeAsync();
        return http1;
    }
}
