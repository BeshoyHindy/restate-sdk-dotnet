using System.Collections.Concurrent;
using System.Diagnostics;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     The server puts the trace context of an attempt in its HTTP request. The input headers hold
///     what the original caller sent, which skips every span of the server.
/// </summary>
public class TraceParentTests : IClassFixture<WireHost>
{
    private const string Trace = "0af7651916cd43dd8448eb211c80319c";
    private const string CallerSpan = "bbbbbbbbbbbbbbbb";
    private const string AttemptSpan = "aaaaaaaaaaaaaaaa";
    private const string AspNetCore = "Microsoft.AspNetCore";

    private readonly ConcurrentDictionary<ActivitySpanId, Activity> _started = new();
    private readonly WireHost _host;
    private readonly ServerJournal _journal;
    private Activity? _span;

    public TraceParentTests(WireHost host)
    {
        _host = host;
        _journal = InvocationWithoutTrace();
        _journal.AddCallerHeader("traceparent", $"00-{Trace}-{CallerSpan}-01");
    }

    [Fact]
    public async Task Kestrel_SpanIsChildOfTheAttempt()
    {
        using var listener = Record("Restate.Sdk");
        _journal.RequestHeaders["traceparent"] = $"00-{Trace}-{AttemptSpan}-01";

        await _host.AttemptAsync(_journal);

        // ASP.NET Core creates an activity for its own log lines here, but no trace shows it, so a
        // span under that one would look like it lost its parent.
        Assert.Equal(AttemptSpan, _span?.ParentSpanId.ToHexString());
        Assert.Equal(Trace, _span?.TraceId.ToHexString());
    }

    [Fact]
    public async Task Kestrel_AspNetCoreIsTraced_SpanIsChildOfItsRequest()
    {
        using var listener = Record("Restate.Sdk", AspNetCore);
        _journal.RequestHeaders["traceparent"] = $"00-{Trace}-{AttemptSpan}-01";

        await _host.AttemptAsync(_journal);

        var request = _started[_span!.ParentSpanId];
        Assert.Equal(AspNetCore, request.Source.Name);
        Assert.Equal(AttemptSpan, request.ParentSpanId.ToHexString());
    }

    [Fact]
    public async Task Kestrel_ServerDoesNotTrace_SpanIsChildOfTheCaller()
    {
        using var listener = Record("Restate.Sdk", AspNetCore);

        await _host.AttemptAsync(_journal);

        Assert.Equal(CallerSpan, _span?.ParentSpanId.ToHexString());
    }

    /// <summary>
    ///     The activity of ASP.NET Core for its own log lines is not sampled. The default sampler of
    ///     OpenTelemetry drops a span below such a parent, and nobody would see that the span is missing.
    /// </summary>
    [Fact]
    public async Task Kestrel_NobodyTraces_SpanStartsATraceOfItsOwn()
    {
        using var listener = Record("Restate.Sdk");
        var journal = InvocationWithoutTrace();

        await _host.AttemptAsync(journal);

        Assert.Equal("Restate.Sdk", _span?.Source.Name);
        Assert.Equal(default, _span!.ParentSpanId);
        Assert.True(_span.Recorded);
    }

    [Fact]
    public async Task Kestrel_OnlyAspNetCoreIsTraced_SpanIsChildOfItsRequest()
    {
        using var listener = Record("Restate.Sdk", AspNetCore);
        var journal = InvocationWithoutTrace();

        await _host.AttemptAsync(journal);

        Assert.Equal(AspNetCore, _started[_span!.ParentSpanId].Source.Name);
    }

    [Fact]
    public async Task Lambda_SpanIsChildOfTheAttempt()
    {
        using var listener = Record("Restate.Sdk");
        _journal.RequestHeaders["Traceparent"] = $"00-{Trace}-{AttemptSpan}-01";

        await _host.LambdaAttemptAsync(_journal);

        Assert.Equal(AttemptSpan, _span?.ParentSpanId.ToHexString());
    }

    /// <summary>A program can record an activity that it made without a source. The span stays below it.</summary>
    [Fact]
    public async Task Lambda_RecordedActivityWithoutASource_IsTheParent()
    {
        using var listener = Record("Restate.Sdk");
        using var own = new Activity("own");
        own.ActivityTraceFlags = ActivityTraceFlags.Recorded;
        own.Start();
        var journal = InvocationWithoutTrace();

        await _host.LambdaAttemptAsync(journal);

        Assert.Equal("Restate.Sdk", _span?.Source.Name);
        Assert.Equal(own.SpanId, _span!.ParentSpanId);
    }

    private ServerJournal InvocationWithoutTrace()
    {
        return WireHost.Invocation(_ =>
        {
            _span = Activity.Current;
            return Task.FromResult("done");
        });
    }

    /// <summary>Listens to the sources, and samples as OpenTelemetry does by default: as the parent says.</summary>
    private ActivityListener Record(params string[] sources)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => sources.Contains(source.Name),
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent == default || options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
                    ? ActivitySamplingResult.AllDataAndRecorded
                    : ActivitySamplingResult.None,
            ActivityStarted = activity => _started[activity.SpanId] = activity
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
