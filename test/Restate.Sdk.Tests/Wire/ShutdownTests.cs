using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>Has a name of its own, because a meter listener hears every test.</summary>
[Service(Name = "ShutdownMetered")]
public class ShutdownMeteredService
{
    [Handler]
    public Task<string> Run(Context ctx, string script)
    {
        return ScriptedService.Scripts[script](ctx);
    }
}

/// <summary>
///     What an attempt does when its host stops: a wait for Restate suspends, and a step that executes
///     still ends and stores its result. Every test stops a host of its own.
/// </summary>
public sealed class ShutdownTests : IAsyncLifetime
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly WireHost _next = new();
    private readonly TaskCompletionSource _stepMayEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stepStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WireHost _stopping = new();
    private int _steps;

    public async Task InitializeAsync()
    {
        await _stopping.InitializeAsync();
        await _next.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        _stepMayEnd.TrySetResult();
        await _stopping.DisposeAsync();
        await _next.DisposeAsync();
    }

    [Fact]
    public async Task WaitingHandler_SuspendsAtOnceAndGoesOnElsewhere()
    {
        var journal = WireHost.Invocation(SleepAsync);
        using var attempt = await _stopping.OpenAsync(journal);
        await attempt.UntilAsync(MessageType.SleepCommand);
        var time = Stopwatch.StartNew();

        // StopAsync comes second: it closes the connection, and HttpClient then drops what is not read yet.
        _stopping.BeginStop();
        Assert.Equal("suspended", await attempt.FinishAsync());
        await _stopping.StopAsync();

        Assert.InRange(time.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal("Sleep", journal.WaitsFor);
        journal.FinishSleep();
        Assert.Equal("output \"slept\"", await _next.AttemptAsync(journal));
    }

    [Fact]
    public async Task Frames_AreThoseOfANormalSuspension()
    {
        var normal = await EndAsync(attempt => attempt.CloseRequest());
        var stopped = await EndAsync(_ => _stopping.BeginStop());

        Assert.StartsWith("Suspension", normal[^1], StringComparison.Ordinal);
        Assert.Equal(normal, stopped);
        return;

        async Task<List<string>> EndAsync(Action<OpenAttempt> end)
        {
            using var attempt = await _stopping.OpenAsync(WireHost.Invocation(async ctx =>
            {
                await ctx.Run("step", () => 1);
                ctx.Awakeable<string>();
                return await ctx.Race(ctx.Signal<string>("approved"), CallFuture(ctx));
            }));
            await attempt.UntilAsync(MessageType.CallCommand);
            end(attempt);
            await attempt.FinishAsync();
            return attempt.Received.ConvertAll(frame => $"{frame.Type} {Convert.ToHexString(frame.Payload)}");
        }
    }

    [Fact]
    public async Task StepThatExecutes_EndsAndIsStoredOnce()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            ctx.Awakeable<string>(); // Sends a frame, so that the response starts.
            var result = await ctx.Run("step", StepAsync);
            await ctx.Sleep(Hour);
            return result;
        });

        Assert.Equal("suspended", await StopDuringTheStepAsync(journal));

        Assert.Equal("Run(step) Sleep", journal.Commands);
        journal.FinishSleep();
        Assert.Equal("output \"done\"", await _next.AttemptAsync(journal));
        Assert.Equal(1, _steps);
    }

    /// <summary>The call is a wait for Restate, but suspending on it would drop the step.</summary>
    [Theory]
    [InlineData("Race")]
    [InlineData("Any")]
    [InlineData("WaitAll")]
    public async Task StepBesideAnotherWait_EndsAndIsStoredOnce(string combinator)
    {
        var journal = WireHost.Invocation(ctx =>
            FirstAsync(ctx, combinator, ctx.RunAsync("step", StepAsync), CallFuture(ctx)));

        Assert.Equal("output \"done\"", await StopDuringTheStepAsync(journal));
        Assert.Equal(1, _steps);
    }

    /// <summary>The host stops first, so the other wait has already ended when the step starts.</summary>
    [Theory]
    [InlineData("Race")]
    [InlineData("WaitAll")]
    public async Task StepThatStartsWhileTheHostStops_EndsAndIsStoredOnce(string combinator)
    {
        var journal = WireHost.Invocation(ctx =>
            AfterTheStopAsync(ctx, combinator, StepAsync));

        Assert.Equal("suspended", await StartAStepAfterTheStopAsync(journal));

        // Restate has the result of the step already, so the next attempt does not wait for the call.
        Assert.Contains("Run(step)", journal.WaitsFor, StringComparison.Ordinal);
        Assert.Equal("output \"done\"", await _next.AttemptAsync(journal));
        Assert.Equal(1, _steps);
    }

    [Fact]
    public async Task StepThatEndsWhileTheHandlerCleansUp_WakesTheInvocation()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            try
            {
                return await AfterTheStopAsync(ctx, "Race", StepAsync);
            }
            finally
            {
                await _stepMayEnd.Task;
                await Task.Delay(200); // Time for the step to end first.
            }
        });

        Assert.Equal("suspended", await StartAStepAfterTheStopAsync(journal));
        Assert.Contains("Run(step)", journal.WaitsFor, StringComparison.Ordinal);
    }

    /// <summary>A step without a result never wakes the invocation, so the attempt has to ask for a retry.</summary>
    [Fact]
    public async Task StepThatStartsWhileTheHostStopsAndFails_IsRetried()
    {
        var journal = WireHost.Invocation(ctx => AfterTheStopAsync(ctx, "Race", async () =>
        {
            var result = await StepAsync();
            return _steps > 1 ? result : throw new HttpRequestException("Connection refused.");
        }));

        Assert.Equal("error 500", await StartAStepAfterTheStopAsync(journal));
        using var retry = await _next.OpenAsync(journal);
        Assert.Equal("output \"done\"", await retry.FinishAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResultThatArrivesWhileTheHostStops_IsNotLost(bool stopFirst)
    {
        for (var i = 0; i < 25; i++)
        {
            var host = new WireHost();
            await host.InitializeAsync();
            var journal = WireHost.Invocation(async ctx => await ctx.Race(ctx.Signal<string>("never"), CallFuture(ctx)));
            using (var attempt = await host.OpenAsync(journal))
            {
                await attempt.UntilAsync(MessageType.CallCommand);
                if (stopFirst)
                    host.BeginStop();
                attempt.Send(journal.FinishCall("called"));
                if (!stopFirst)
                    host.BeginStop();

                if (await attempt.FinishAsync() == "suspended")
                {
                    Assert.Equal("Call", journal.WaitsFor);
                    await _next.AttemptAsync(journal);
                }
            }

            Assert.Equal("output \"called\"", journal.Outcome);
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancelWhileTheHostStops_FailsTheInvocation()
    {
        var journal = WireHost.Invocation(SleepAsync);
        using var attempt = await _stopping.OpenAsync(journal);
        await attempt.UntilAsync(MessageType.SleepCommand);

        _stopping.BeginStop();
        attempt.Send(journal.Cancel());

        if (await attempt.FinishAsync() == "suspended")
            await _next.AttemptAsync(journal);
        Assert.Equal("failed 409", journal.Outcome);
    }

    [Fact]
    public async Task EndOfTheRequestWhileTheHostStops_SuspendsOnce()
    {
        var journal = WireHost.Invocation(SleepAsync);
        using var attempt = await _stopping.OpenAsync(journal);
        await attempt.UntilAsync(MessageType.SleepCommand);

        _stopping.BeginStop();
        attempt.CloseRequest();

        Assert.Equal("suspended", await attempt.FinishAsync());
        Assert.Single(attempt.Received, frame => frame.Type == MessageType.Suspension);
    }

    /// <summary>The stop comes before the attempt reads its journal, and the stored results still count.</summary>
    [Fact]
    public async Task AttemptThatStartsWhileTheHostStops_ReplaysAndSuspendsAtTheFirstOpenWait()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("step", StepAsync);
            await CallFuture(ctx).GetResult();
            return await SleepAsync(ctx);
        });
        _stepMayEnd.SetResult();
        Assert.Equal("suspended", await _next.AttemptAsync(journal));
        journal.FinishCall("called");
        _stopping.BeginStop();

        using (var attempt = await _stopping.OpenAsync(journal))
            Assert.Equal("suspended", await attempt.FinishAsync());

        Assert.Equal("Run(step) Call Sleep", journal.Commands);
        Assert.Equal("Sleep", journal.WaitsFor);
        Assert.Equal(1, _steps);
    }

    [Fact]
    public async Task AppWithItsOwnHost_CountsASuspensionAndLogsNoError()
    {
        var outcomes = new ConcurrentQueue<object?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meters) =>
        {
            if (instrument.Meter.Name == RestateMetrics.MeterName && instrument.Name == "restate.sdk.invocations")
                meters.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var all = tags.ToArray().ToDictionary();
            if (Equals(all["restate.service"], "ShutdownMetered"))
                outcomes.Enqueue(all["outcome"]);
        });
        listener.Start();
        var log = new ErrorLog();
        var host = new WireHost(OwnApp(Patience, log));
        await host.InitializeAsync();
        var journal = WireHost.Invocation(SleepAsync);

        using var attempt = await host.OpenAsync(journal, path: "/invoke/ShutdownMetered/Run");
        await attempt.UntilAsync(MessageType.SleepCommand);
        var stop = host.StopAsync();

        try
        {
            await attempt.FinishAsync();
        }
        catch (HttpProtocolException)
        {
            // The host closed the connection right behind its answer. HttpClient then drops what the test
            // has not read yet, so the outcome is checked below, on the side of the host.
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await host.DisposeAsync();
        Assert.Equal("suspended", Assert.Single(outcomes));
        Assert.Empty(log.Messages);
    }

    [Fact]
    public async Task HandlerThatWaitsForSomethingElse_KeepsTheShutdownTimeout()
    {
        var aborted = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new Stopwatch();
        var host = new WireHost(OwnApp(TimeSpan.FromSeconds(1)));
        await host.InitializeAsync();
        var journal = WireHost.Invocation(async ctx =>
        {
            ctx.Awakeable<string>(); // Sends a frame, so that the response starts.
            try
            {
                await Task.Delay(Timeout.Infinite, ctx.Aborted);
            }
            finally
            {
                aborted.SetResult(time.Elapsed);
            }

            return "";
        });
        using var attempt = await host.OpenAsync(journal, path: "/invoke/ShutdownMetered/Run");

        time.Start();
        await host.StopAsync();

        Assert.InRange(await aborted.Task.WaitAsync(Patience), TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(10));
        await host.DisposeAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Container_CreatesTheHandlerWithTheLifetimeItHas(bool hasLifetime, bool hasTelemetry)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRestate(options => options.AddService<ScriptedService>());
        if (hasLifetime)
            services.AddSingleton<IHostApplicationLifetime>(new StoppingLifetime());
        if (hasTelemetry)
            services.AddSingleton(new RestateTelemetryOptions());
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        Assert.Equal(hasLifetime, SeesTheStop(provider.GetRequiredService<InvocationHandler>()));
        Assert.Equal(hasLifetime, SeesTheStop(ActivatorUtilities.CreateInstance<InvocationHandler>(provider)));
    }

    private static bool SeesTheStop(InvocationHandler handler)
    {
        var token = typeof(InvocationHandler).GetField("_hostStopping", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((CancellationToken)token.GetValue(handler)!).IsCancellationRequested;
    }

    private static WebApplication OwnApp(TimeSpan shutdownTimeout, ILoggerProvider? log = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        if (log is not null)
            builder.Logging.AddProvider(log);
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenAnyIP(0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = shutdownTimeout);
        builder.Services.AddRestate(options => options.AddService<ShutdownMeteredService>());
        var app = builder.Build();
        app.MapRestate();
        return app;
    }

    private static async Task<string> SleepAsync(Context ctx)
    {
        await ctx.Sleep(Hour);
        return "slept";
    }

    private static IDurableFuture<string> CallFuture(Context ctx)
    {
        return ctx.CallFuture<string>("Other", "Handle", (object?)1);
    }

    private static async Task<string> FirstAsync(Context ctx, string combinator, params IDurableFuture<string>[] futures)
    {
        if (combinator == "Race")
            return await ctx.Race(futures);
        if (combinator == "Any")
            return await ctx.Any(futures);
        await foreach (var (future, _) in ctx.WaitAll(futures))
            return await ((IDurableFuture<string>)future).GetResult();
        return "";
    }

    private async Task<string> AfterTheStopAsync(Context ctx, string combinator, Func<Task<string>> step)
    {
        ctx.Awakeable<string>(); // Sends a frame, so that the response starts.
        await _stopped.Task;
        var call = CallFuture(ctx);
        return await FirstAsync(ctx, combinator, call, ctx.RunAsync("step", step));
    }

    private async Task<string> StartAStepAfterTheStopAsync(ServerJournal journal)
    {
        using var attempt = await _stopping.OpenAsync(journal);
        _stopping.BeginStop();
        _stopped.SetResult();
        return await EndTheStepAsync(attempt);
    }

    private async Task<string> StopDuringTheStepAsync(ServerJournal journal)
    {
        using var attempt = await _stopping.OpenAsync(journal);
        await _stepStarted.Task.WaitAsync(Patience);
        _stopping.BeginStop();
        return await EndTheStepAsync(attempt);
    }

    private async Task<string> EndTheStepAsync(OpenAttempt attempt)
    {
        await _stepStarted.Task.WaitAsync(Patience);
        await Task.Delay(100); // Time for a wrong suspension.
        _stepMayEnd.SetResult();
        return await attempt.FinishAsync();
    }

    private async Task<string> StepAsync()
    {
        Interlocked.Increment(ref _steps);
        _stepStarted.TrySetResult();
        await _stepMayEnd.Task;
        return "done";
    }

    private sealed class StoppingLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping { get; } = new(true);
        public CancellationToken ApplicationStopped => default;

        public void StopApplication()
        {
        }
    }

    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= LogLevel.Error;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
