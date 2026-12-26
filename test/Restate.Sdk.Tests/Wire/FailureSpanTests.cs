using System.Collections.Concurrent;
using System.Diagnostics;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>A failure shows on the span of the step and of the attempt. An attempt that suspends has not failed.</summary>
public sealed class FailureSpanTests : IAsyncLifetime, IDisposable
{
    private const string Attempt = "ScriptedService/Run";
    private const string Step = "restate.run";

    private readonly WireHost _host = new(RestateHost.CreateBuilder()
        .AddService<ScriptedService>()
        .ConfigureTelemetry(telemetry => telemetry.EnableOperationActivities = true)
        .WithPort(0)
        .Build());

    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _stopped = new();
    private ActivityTraceId _trace;

    public FailureSpanTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Restate.Sdk",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Enqueue
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public Task InitializeAsync()
    {
        return _host.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        return _host.DisposeAsync();
    }

    public void Dispose()
    {
        _listener.Dispose();
    }

    [Fact]
    public async Task FailedStep_IsAnErrorOfTheStepAndOfTheAttempt()
    {
        await AttemptAsync(async ctx =>
            await ctx.Run<string>("charge card", () => throw new HttpRequestException("down")));

        AssertFailed(Step, "System.Net.Http.HttpRequestException", "down");
        AssertFailed(Attempt, "System.Net.Http.HttpRequestException", "down");
    }

    [Fact]
    public async Task StepWhosePolicyIsUsedUp_HasOneException()
    {
        var policy = new RetryPolicy { InitialDelay = TimeSpan.Zero, MaxAttempts = 100 };

        await AttemptAsync(async ctx =>
            await ctx.Run<string>("charge card", () => throw new HttpRequestException("down"), policy));

        const string message = "Run 'charge card' failed after 100 attempt(s): down";
        AssertFailed(Step, "Restate.Sdk.TerminalException", message);
        AssertFailed(Attempt, "Restate.Sdk.TerminalException", message);
    }

    [Fact]
    public async Task HandlerThatFailsAfterAStep_IsNoErrorOfTheStep()
    {
        await AttemptAsync(async ctx =>
        {
            await ctx.Run("reserve", () => 1);
            throw new TerminalException("sold out", 409);
        });

        AssertNotFailed(Step);
        AssertFailed(Attempt, "Restate.Sdk.TerminalException", "sold out");
    }

    [Fact]
    public async Task StepThatFailsWhileTheHandlerWaits_IsAnErrorOfTheAttempt()
    {
        await AttemptAsync(async ctx => await ctx.Race(
            ctx.RunAsync<string>("charge card", async () =>
            {
                await Task.Delay(100);
                throw new HttpRequestException("down");
            }),
            ctx.CallFuture<string>("Other", "Handle", (object?)1)));

        AssertFailed(Attempt, "System.Net.Http.HttpRequestException", "down");
    }

    [Fact]
    public async Task JournalMismatch_IsAnErrorOfTheAttempt()
    {
        await AttemptAsync(async ctx => await ctx.Run("new", () => ""), journal =>
            journal.Add(MessageType.RunCommand, new Gen.RunCommandMessage { Name = "old", ResultCompletionId = 1 }));

        var attempt = Single(Attempt);
        Assert.Equal(ActivityStatusCode.Error, attempt.Status);
        Assert.Equal("exception", Assert.Single(attempt.Events).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Suspension_IsNoError(bool insideAStep)
    {
        await AttemptAsync(async ctx =>
        {
            if (insideAStep)
                await ctx.Run("wait", async () => await ctx.Sleep(TimeSpan.FromHours(1)));
            await ctx.Sleep(TimeSpan.FromHours(1));
            return "";
        });

        AssertNotFailed(Attempt);
        if (insideAStep)
            AssertNotFailed(Step);
    }

    [Fact]
    public async Task LostConnection_IsNoError()
    {
        using var attempt = await _host.OpenAsync(Invocation(async ctx =>
        {
            await ctx.Run("long step", () => Task.Delay(Timeout.Infinite, ctx.Aborted));
            return "";
        }));
        await attempt.UntilAsync(MessageType.RunCommand);

        attempt.Abort();

        await UntilTheSpanEndsAsync();
        AssertNotFailed(Step);
        AssertNotFailed(Attempt);
    }

    private async Task AttemptAsync(Func<Context, Task<string>> body, Action<ServerJournal>? prepare = null)
    {
        var journal = Invocation(body);
        prepare?.Invoke(journal);
        await _host.AttemptAsync(journal);
        await UntilTheSpanEndsAsync();
    }

    private async Task UntilTheSpanEndsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!_stopped.Any(span => span.TraceId == _trace && span.DisplayName == Attempt))
            await Task.Delay(20, timeout.Token);
    }

    private ServerJournal Invocation(Func<Context, Task<string>> body)
    {
        return WireHost.Invocation(ctx =>
        {
            _trace = Activity.Current!.TraceId;
            return body(ctx);
        });
    }

    private void AssertFailed(string name, string type, string message)
    {
        var span = Single(name);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(message, span.StatusDescription);
        var exception = Assert.Single(span.Events);
        Assert.Equal("exception", exception.Name);
        var tags = exception.Tags.ToDictionary();
        Assert.Equal(type, tags["exception.type"]);
        Assert.Equal(message, tags["exception.message"]);
    }

    private void AssertNotFailed(string name)
    {
        var span = Single(name);
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
        Assert.Empty(span.Events);
    }

    private Activity Single(string name)
    {
        return Assert.Single(_stopped, span => span.TraceId == _trace && span.DisplayName == name);
    }
}
