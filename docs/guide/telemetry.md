# Telemetry

The SDK ships OpenTelemetry-compatible instrumentation out of the box. Both the
`System.Diagnostics.ActivitySource` and the `System.Diagnostics.Metrics.Meter` it publishes are
named `Restate.Sdk`, and both are static — nothing has to be resolved from dependency injection,
so the same instruments work under AWS Lambda and Native AOT.

Nothing is emitted until something listens. With no metric listener the instruments short-circuit,
and with no activity listener the SDK skips span creation entirely rather than allocating an
`Activity` per invocation.

## Wiring it up

Add the packages of OpenTelemetry. `GreeterService` is on [this page](example-services.md).

```bash
dotnet add package OpenTelemetry.Extensions.Hosting
dotnet add package OpenTelemetry.Instrumentation.AspNetCore
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

### ASP.NET Core

```csharp
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRestate(opts =>
{
    opts.AddService<GreeterService>();
    opts.Telemetry.EnableOperationActivities = true;
});

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource("Restate.Sdk")
        .AddAspNetCoreInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddMeter("Restate.Sdk")
        .AddOtlpExporter());

var app = builder.Build();
app.MapRestate();
await app.RunAsync();
```

Two lines are optional. `AddAspNetCoreInstrumentation()` adds a span for each HTTP request of Restate.
`EnableOperationActivities` adds spans for the [operations](#per-operation-activities) of a handler.

### RestateHost

`RestateHost` has no `Services`, so start OpenTelemetry beside it, with the same packages.

```csharp
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Restate.Sdk.Hosting;

using var traces = Sdk.CreateTracerProviderBuilder()
    .AddSource("Restate.Sdk")
    .AddAspNetCoreInstrumentation()
    .AddOtlpExporter()
    .Build();

using var metrics = Sdk.CreateMeterProviderBuilder()
    .AddMeter("Restate.Sdk")
    .AddOtlpExporter()
    .Build();

await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .ConfigureTelemetry(o => o.EnableOperationActivities = true)
    .Build()
    .RunAsync();
```

### AWS Lambda

Add the package `OpenTelemetry.Exporter.OpenTelemetryProtocol`. `ExportProcessorType.Simple` sends each
span when it ends. By default spans are sent later in the background, and Lambda can stop the function
before that.

```csharp
using OpenTelemetry;
using OpenTelemetry.Trace;
using Restate.Sdk;

public class Handler : RestateLambdaHandler
{
    private readonly TracerProvider _traces = Sdk.CreateTracerProviderBuilder()
        .AddSource("Restate.Sdk")
        .AddOtlpExporter(otlp => otlp.ExportProcessorType = ExportProcessorType.Simple)
        .Build();

    public override void Register()
    {
        Bind<GreeterService>();
        ConfigureTelemetry(o => o.EnableOperationActivities = true);
    }
}
```

Call `ConfigureTelemetry` in `Register`. Later it throws an `InvalidOperationException`.

The exporter sends to `http://localhost:4317`. For another address, set the environment variable
`OTEL_EXPORTER_OTLP_ENDPOINT`.

## Metrics

Three instruments are recorded once per invocation attempt — never per journal operation.

| Instrument | Kind | Unit | Meaning |
|------------|------|------|---------|
| `restate.sdk.invocations` | `Counter<long>` | `{invocation}` | Completed invocation attempts |
| `restate.sdk.invocation.duration` | `Histogram<double>` | `s` | Duration of the attempt in seconds |
| `restate.sdk.journal.replayed_commands` | `Histogram<long>` | `{entry}` | Journal entries that exist when the attempt starts: commands, including the input command, and notifications, such as the result of a step |

`restate.sdk.invocations` and `restate.sdk.invocation.duration` carry three tags:

| Tag | Value |
|-----|-------|
| `restate.service` | The registered Service, Virtual Object, or Workflow name |
| `restate.handler` | The handler name |
| `outcome` | How the attempt ended |

`restate.sdk.journal.replayed_commands` carries `restate.service` and `restate.handler` only. It
deliberately has no `outcome` tag: replay depth describes where an attempt started, not how it
finished, and tagging it by outcome would make the histogram hard to aggregate.

The duration histogram has buckets from 5 milliseconds to 5 minutes. The OpenTelemetry SDK uses them
from version 1.10 on. To choose other buckets, add a view.

`outcome` is one of:

| Value | Meaning |
|-------|---------|
| `success` | The handler completed and its output was journaled |
| `terminal_error` | The handler threw a `TerminalException`, the [input could not be read](errors.md#input-that-cannot-be-read), or somebody cancelled the invocation — Restate will not retry |
| `error` | The attempt failed with a retryable error |
| `cancelled` | The token `ctx.Aborted` was cancelled before the attempt ended: the connection closed, or the time of the Lambda function ran out |
| `suspended` | The attempt suspended waiting on pending completions or Signals; the runtime resumes it later. An attempt whose connection breaks while the handler waits usually counts here too, but can count as `cancelled`, `error` or `terminal_error` |

A suspended attempt is normal, not a failure: a Workflow that sleeps for a day suspends, and the
counter records one `suspended` attempt now and another attempt when it resumes. Baseline alerting
on `outcome` of `error` rather than "anything that is not `success`".

## Invocation spans

Every invocation attempt opens one span on the `Restate.Sdk` source, named `{Service}/{Handler}`
with `ActivityKind.Server`. Its parent is the first of these that exists:

1. The span that Restate opened for this attempt. Restate sends it in the `traceparent` and
   `tracestate` headers of its request, or of the Lambda event, when its own tracing is on. If you
   also record the spans of ASP.NET Core, its request span sits between the two.
2. The span of the program that started the invocation, from the `traceparent` header it sent to
   Restate.
3. The span that is current when the attempt starts, if you record it. That can be the one of ASP.NET
   Core.

Without a parent, the span starts a trace of its own.

**To get one trace for a handler and the handlers it calls, turn on tracing in Restate**: set
`RESTATE_TRACING_ENDPOINT` on the server, as [Tracing](https://docs.restate.dev/server/monitoring/tracing)
in the Restate documentation shows. Otherwise each called handler starts a new trace.

| Tag | Set |
|-----|-----|
| `restate.invocation.id` | At start |
| `restate.service` | At start |
| `restate.handler` | At start |
| `rpc.service` | At start — mirrors `restate.service` for OpenTelemetry RPC conventions |
| `rpc.method` | At start — mirrors `restate.handler` |
| `rpc.system` | At start — always `restate` |
| `restate.journal.commands` | At completion — journal commands the handler reached in the attempt, including the input command but not the output |
| `restate.replayed` | At completion — `true` when the attempt resumed an existing journal |

The span status is set to `Error` when the attempt ends in a `TerminalException`, a protocol
error, or an unhandled exception. The span then also has the exception as an event. Attempts that end
as `suspended` or `cancelled` leave the status unset — neither is a failure of the handler. An
invocation that somebody cancels normally ends in a `TerminalException` with code 409, so its span has
the status `Error`.

## Per-operation activities

Durable operations can each open a child span beneath the invocation span. This is off by default:
every traced operation allocates an `Activity` on the invocation hot path. Turn it on with
`EnableOperationActivities`, as in the samples above.

| Activity | Started by | Tags |
|----------|-----------|------|
| `restate.run` | `ctx.Run(...)` | `restate.run.name` — the name given to the Run |
| `restate.call` | `ctx.Call(...)`, including the generated typed clients that wrap it | `rpc.service`, `rpc.method` — the invocation target |
| `restate.sleep` | `ctx.Sleep(...)` | `restate.sleep.duration_ms` |

Two things stay true even when the option is on. Activities are still only created while a
listener is attached to the `Restate.Sdk` source, and replayed operations never start one — no
user code runs during replay, so a span there would time the journal read rather than the work.
A `restate.call` span covers the call's asynchronous completion, not just the moment it was sent.

A `restate.run` span covers all tries of its step. If the step fails, the span has the status `Error` and
the exception as an event. A step that a later attempt runs again has no span there: only the span of
that attempt shows the failure. `ctx.RunAsync`, `ctx.CallFuture` and `ctx.Timer` have no span at all.

## Logging

`ctx.Logger` is a replay-aware `ILogger`. It suppresses output while the invocation is replaying
its journal, so a handler that is re-executed after a restart does not duplicate every line it
already logged. A line is silent from the moment when a later step, call or other wait has started.
Until then, each attempt writes it again.

```csharp
using Microsoft.Extensions.Logging;
using Restate.Sdk;

[Service]
public class OrderService
{
    [Handler]
    public async Task<string> Submit(Context ctx, string orderId)
    {
        // Not written again after the step below has started.
        ctx.Logger.LogInformation("Submitting order {OrderId}", orderId);

        return await ctx.Run("charge", () => $"charged:{orderId}");
    }
}
```

The logger's category is the registered Service name, so per-service log levels work the way they
do for any other category. The SDK's own lifecycle logging (started, completed, suspending, protocol
errors) is written under the `Restate.Invocation` category instead, which lets you turn SDK
chatter down without silencing your handlers:

```json
{
  "Logging": {
    "LogLevel": {
      "Restate.Invocation": "Warning"
    }
  }
}
```

To follow one invocation, filter by its id. Each entry has `InvocationId`, `Service` and `Handler` in
its scope, but the console and OpenTelemetry leave scopes out by default. For the console, turn them
on in `appsettings.json`. Both settings are needed, and `json` works in place of `simple`:

```json
{
  "Logging": {
    "Console": {
      "FormatterName": "simple",
      "FormatterOptions": { "IncludeScopes": true }
    }
  }
}
```

For OpenTelemetry, use `builder.Logging.AddOpenTelemetry(logs => logs.IncludeScopes = true)`.

Do not log errors in `catch (Exception)`. When an invocation suspends, the wait throws a
`SuspensionException`, and you would log an error although nothing failed. The SDK logs each exception
that ends an attempt itself, with its stack trace, the service and the handler, under `Restate.Invocation`.
It also logs these warnings there:

| Event id | What happened | What to do |
|----------|---------------|------------|
| 9 | The connection to Restate was lost, so Restate does not get the result of the attempt | If it repeats, a step probably runs longer than the [`InactivityTimeout` and the `AbortTimeout`](service-types.md#options-of-a-handler) together. Raise the `AbortTimeout` or make the step shorter. Once can also mean that Restate was restarted, that somebody killed or paused the invocation, or that this service was stopped before a step had ended. |
| 12 | Restate sent a message that the SDK cannot read | Check that nothing between Restate and the service changes the request, such as a proxy |
| 18 | The last try of a step failed, and its `RetryPolicy` allows no more | Read the exception in the entry |
| 19 | The AWS Lambda function ran out of time | If it repeats, raise the timeout of the function |
| 110 | A step with a `RetryPolicy` failed and runs again. The first 10 failed tries are warnings, then one a minute. The level `Debug` shows them all. | Read the exception in the entry |

ASP.NET Core also logs several lines for each request. `RestateHost` hides them: it sets the category
`Microsoft.AspNetCore` to `Warning`. To see them, set `"Microsoft.AspNetCore": "Information"` in the
same place. With `AddRestate` and `MapRestate`, the settings of your app apply.

`ctx.Logger` needs an `ILoggerFactory`. Under ASP.NET Core one is always in the container. On
Lambda you have to supply it, or nothing is logged: see [AWS Lambda](lambda.md#logs).
