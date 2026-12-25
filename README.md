[![CI](https://github.com/BeshoyHindy/restate-sdk-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/BeshoyHindy/restate-sdk-dotnet/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Restate.Sdk)](https://www.nuget.org/packages/Restate.Sdk)
[![Documentation](https://img.shields.io/badge/doc-reference-blue)](https://docs.restate.dev)
[![Discord](https://img.shields.io/discord/1128210118216007792?logo=discord)](https://discord.gg/skW3AZ6uGd)
[![Twitter](https://img.shields.io/twitter/follow/restatedev.svg?style=social&label=Follow)](https://twitter.com/intent/follow?screen_name=restatedev)

# Restate .NET SDK

> **Pre-release** -- Under active development. APIs may change between releases.
>
> This is a community-driven project, not an official Restate SDK.
> Built by reverse-engineering the Java, TypeScript, and Go SDKs.
> For official SDKs, see [github.com/restatedev](https://github.com/restatedev).

[Restate](https://restate.dev/) is a system for easily building resilient applications using
*distributed durable async/await*. This repository contains a .NET SDK for writing services
that run on the Restate runtime.

## Community

* [Join our online community](https://discord.gg/skW3AZ6uGd) for help, sharing feedback and talking to the community.
* [Check out our documentation](https://docs.restate.dev) to get quickly started!
* [Follow us on Twitter](https://twitter.com/restatedev) for staying up to date.
* [Create a GitHub issue](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues) for requesting a new feature or reporting a problem.
* [Visit the Restate GitHub org](https://github.com/restatedev) for official SDKs and other repositories.

## Using the SDK

### Prerequisites

* .NET 10.0 SDK or later
* [Restate Server](https://restate.dev/get-restate/) or [Restate CLI](https://docs.restate.dev/develop/local_dev/)

  Alternatively, use the included Docker Compose file:

  ```bash
  docker compose up -d
  ```

### Install

```bash
dotnet add package Restate.Sdk
```

Optional packages:

```bash
dotnet add package Restate.Sdk.Testing              # Mock contexts for unit testing
dotnet add package Restate.Sdk.Testing.Containers   # Testcontainers integration harness
dotnet add package Restate.Sdk.Lambda               # AWS Lambda adapter
```

> The Roslyn source generator is bundled with `Restate.Sdk` -- typed clients and service
> definitions are generated automatically at compile time. No additional packages needed.

### Quick Start

Define a service and host it:

```csharp
using Restate.Sdk;
using Restate.Sdk.Hosting;

[Service]
public class GreeterService
{
    [Handler]
    public async Task<string> Greet(Context ctx, string name)
    {
        // Side effect: journaled and replayed on retries
        var greeting = await ctx.Run("build-greeting",
            () => $"Hello, {name}!");

        return greeting;
    }
}

await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .Build()
    .RunAsync();
```

Start the service and register it with Restate:

```bash
dotnet run

restate deployments register http://localhost:9080
```

Invoke the service:

```bash
curl -X POST http://localhost:8080/GreeterService/Greet \
  -H 'content-type: application/json' \
  -d '"World"'
```

### Service Types

Restate supports three service types, each with different consistency and state guarantees.

#### Stateless Service

No state. Multiple invocations run concurrently.

```csharp
[Service]
public class EmailService
{
    [Handler]
    public async Task<bool> SendEmail(Context ctx, EmailRequest request)
    {
        return await ctx.Run("send-email", async () =>
        {
            await emailClient.SendAsync(request.To, request.Subject, request.Body);
            return true;
        });
    }
}
```

#### Virtual Object

Keyed entities with exclusive state access. Only one `[Handler]` runs at a time per key.
`[SharedHandler]` methods can run concurrently with read-only state access.

```csharp
[VirtualObject]
public class Counter
{
    private static readonly StateKey<int> Count = new("count");

    [Handler]
    public async Task<int> Add(ObjectContext ctx, int delta)
    {
        var current = await ctx.Get(Count);
        var next = current + delta;
        ctx.Set(Count, next);
        return next;
    }

    [SharedHandler]
    public async Task<int> Get(SharedObjectContext ctx)
        => await ctx.Get(Count);

    [Handler]
    public Task Reset(ObjectContext ctx)
    {
        ctx.ClearAll();
        return Task.CompletedTask;
    }
}
```

#### Workflow

Long-running durable workflows with state and awakeables for external signaling. The `Run` handler
executes exactly once per workflow ID. Workflow promises (`ctx.Promise<T>()`) are also available
for signaling between handlers.

```csharp
[Workflow]
public class SignupWorkflow
{
    private static readonly StateKey<string> Status = new("status");

    [Handler]
    public async Task<bool> Run(WorkflowContext ctx, SignupRequest request)
    {
        ctx.Set(Status, "creating-account");

        var accountId = await ctx.Run("create-account",
            () => AccountService.Create(request.Email, request.Name));

        ctx.Set(Status, "awaiting-verification");

        // Awakeable: a durable promise resolved by an external system.
        // Pass awakeable.Id to the external system; await awakeable.Value to block.
        var awakeable = ctx.Awakeable<string>();

        await ctx.Run("send-verification-email",
            () =>
            {
                EmailService.SendVerification(request.Email, awakeable.Id);
                return Task.CompletedTask;
            });

        // Workflow suspends here until the external system resolves the awakeable
        await awakeable.Value;

        ctx.Set(Status, "completed");
        return true;
    }

    [SharedHandler]
    public async Task<string> GetStatus(SharedWorkflowContext ctx)
        => await ctx.Get(Status) ?? "unknown";
}
```

### Durable Building Blocks

The `Context` object provides durable operations that are automatically journaled and replayed:

```csharp
// Side effects (journaled, replayed on retries)
var result = await ctx.Run("name", async () => await FetchDataAsync());
var value = await ctx.Run("name", () => ComputeSync());
await ctx.Run("name", () => stream.WriteAsync(data)); // Run awaits a Task or ValueTask

// Side effects with retry policy (custom backoff per operation)
var data = await ctx.Run("fetch", async () => await FetchDataAsync(),
    RetryPolicy.FixedAttempts(5));
var computed = await ctx.Run("compute", () => ComputeSync(),
    RetryPolicy.Default);
await ctx.Run("fire-and-forget", async () => await NotifyAsync(),
    new RetryPolicy
    {
        InitialDelay = TimeSpan.FromSeconds(1),
        ExponentiationFactor = 3.0,
        MaxDelay = TimeSpan.FromSeconds(30),
        MaxAttempts = 10,
        MaxDuration = TimeSpan.FromMinutes(5)
    });

// Service-to-service calls (retried, exactly-once)
var response = await ctx.Call<string>("GreeterService", "Greet", "Alice");
var count = await ctx.Call<int>("CounterObject", "my-key", "Add", 1);

// Calls with idempotency key (exactly-once deduplication)
var txnId = await ctx.Call<string>("PaymentService", "Charge", request,
    CallOptions.WithIdempotencyKey("order-123"));

// Calls in a concurrency scope, optionally narrowed by a limit key
var quote = await ctx.Call<string>("PricingService", "Quote", request,
    CallOptions.WithScope("tenant-a", "customer-7"));
var pricing = ctx.CallFuture<string>("PricingService", "Quote", request,
    CallOptions.WithScope("tenant-a"));

// One-way sends (fire-and-forget, returns InvocationHandle for tracking)
InvocationHandle handle = await ctx.Send("EmailService", "SendEmail", request);
await ctx.Send("ReminderService", "Remind", data, delay: TimeSpan.FromHours(1));
await ctx.Send("EmailService", "SendEmail", request,
    SendOptions.WithScope("tenant-a", "customer-7"));

// Cancel a running invocation
await ctx.CancelInvocation("inv-id-to-cancel");

// Durable timers (survive restarts)
await ctx.Sleep(TimeSpan.FromMinutes(5));

// Non-blocking timer (returns a future for use with combinators)
var timer = ctx.Timer(TimeSpan.FromMinutes(5));

// Awakeables (promises resolved by external systems)
var awakeable = ctx.Awakeable<string>();
// pass awakeable.Id to external system, then:
var payload = await awakeable.Value;
// an awakeable is a durable future too, so it composes with the combinators
var settled = await ctx.Race(awakeable, ctx.Signal<string>("cancelled"));

// Signals (resolved by name against this invocation handle, compose with combinators)
var approval = ctx.Signal<string>("approval");
var decision = await approval.GetResult();

// Resolve or reject a signal on another invocation through its handle
InvocationHandle target = await ctx.Send("ReviewService", "Review", request);
await target.ResolveSignal(ctx, "approval", "granted");
await target.RejectSignal(ctx, "approval", "not approved");

// Non-blocking futures and combinators
var f1 = ctx.RunAsync<int>("a", () => Task.FromResult(1));
var f2 = ctx.RunAsync<int>("b", () => Task.FromResult(2));
var results = await ctx.All(f1, f2);     // wait for all
var winner = await ctx.Race(f1, f2);     // first to complete

// Replay-safe random
var id = ctx.Random.NextGuid();
var n = ctx.Random.Next(1, 100);

// Replay-safe console (silent during replay)
ctx.Console.Log("processing...");

// Durable timestamp
var now = await ctx.Now();

// Context properties
var invocationId = ctx.InvocationId;    // unique ID for this invocation
var headers = ctx.Headers;              // request headers; names match in any case
CancellationToken ct = ctx.Aborted;     // fires when invocation is cancelled
```

#### Scope and limit key

> New in 0.3.0.

A **scope** is a named server-side concurrency limit: invocations sent into it run under the limit
configured for that scope on the server. A **limit key** narrows that limit further, to the
invocations inside the scope sharing the same key (one tenant, one customer, one device). Both are
optional, both are set through `CallOptions` / `SendOptions`, and a limit key without a scope is
rejected — the server only honours one inside a scope.

They are available on calls, call futures, and sends, in both the untyped and typed forms, on the
generated typed clients, and on the ingress client:

```csharp
// Generated typed clients take the same options
var client = ctx.ServiceClient<IPricingServiceClient>();
var quote = await client.QuoteAsync(request, CallOptions.WithScope("tenant-a", "customer-7"));

var sender = ctx.ServiceSendClient<IEmailServiceSendClient>(SendOptions.WithScope("tenant-a"));
await sender.SendEmailSend(request);
```

Scope and limit key are protocol v7 fields on the call command, so a handler needs a server that
negotiates v7 (restate-server 1.8 does by default); the ingress client carries them in the request
instead and needs no negotiation. See the
[scope and limit key guide](docs/guide/scope-and-limit-key.md).

#### Signals

> New in 0.3.0.

A **signal** is a durable value delivered to a running invocation from outside it. The handler awaits
it by name and suspends until it is completed; whoever holds the **invocation handle** resolves or
rejects it. Unlike an awakeable, a named signal needs no id passed around -- the name is the
rendezvous point.

```csharp
[Workflow]
public class ReviewWorkflow
{
    [Handler]
    public async Task<string> Run(WorkflowContext ctx, ReviewRequest request)
    {
        // Suspends here until someone completes the signal named "approval"
        var decision = await ctx.Signal<string>("approval").GetResult();
        return decision;
    }
}
```

New in 0.4.0: the unnamed `ctx.Signal<T>()` returns a `SignalHandle<T>` carrying the index this
invocation allocated for the signal, alongside the future. The handle is itself a durable future,
and the awaiting handler publishes its index so no resolver has to assume which one it got:

```csharp
private static readonly StateKey<int> SignalIndex = new("signalIndex");

[Handler]
public async Task<string> Run(WorkflowContext ctx, ReviewRequest request)
{
    SignalHandle<string> handle = ctx.Signal<string>();
    ctx.Set(SignalIndex, handle.Index);     // publish it for the resolver to address
    return await handle.GetResult();
}
```

The completing side addresses the target invocation through the handle its send returned:

```csharp
InvocationHandle target = await ctx.Send("ReviewWorkflow", request.Id, "Run", request);

// Resolve the signal the target awaits by name...
await target.ResolveSignal(ctx, "approval", "granted");

// ...or reject it: the awaiting handler fails with the reason
await target.RejectSignal(ctx, "approval", "not approved");

// Unnamed signals are addressed by index instead of name. The awaiting handler reads the index
// from the handle ctx.Signal<T>() returns (handle.Index) and publishes it -- in state, or by
// calling the resolver -- so nobody has to assume which index it allocated.
await target.ResolveSignal(ctx, signalIndex, "granted");
```

Signals are durable futures, so they compose with `All`, `Race`, `Any` and `AllSettled` like any
other. From outside the runtime, `RestateClient.ResolveSignal` and `RestateClient.RejectSignal`
complete a signal by id -- the id an invocation hands out with `ctx.Awakeable<T>().Id`.

> Signal an invocation only once it has started. On restate-server 1.8.1 and later a signal sent to
> an invocation that has not started yet -- one waiting out a delayed send, or queued behind another
> call to the same virtual-object key -- is dropped, and the handler then waits for a signal that
> never arrives. Awakeable completions are affected the same way. The operator can change that by
> setting `experimental-enable-preflight-signal-recording = true` on the server, which records
> signals for an invocation that has not started. It requires every node to run 1.8.1 or later, and
> it is one-way: once a partition has it enabled, the cluster can no longer be rolled back below
> 1.8.1.

#### Named state entries

> New in 0.4.0.

Every durable state operation takes an optional entry name beside its key. The name labels the
journal entry, so the Restate UI shows `load-count` instead of an anonymous state read -- the same
thing `ctx.Run` already does for side effects. It is observability only: it does not change what is
read or written, replay does not compare it, and omitting it records exactly the entry it always
did.

```csharp
private static readonly StateKey<int> Count = new("count");

// ObjectContext (or WorkflowContext): the name is the last argument of every state operation
var current = await ctx.Get(Count, "load-count");
ctx.Set(Count, current + 1, "bump-count");
ctx.Clear("count", "reset-count");
ctx.ClearAll("wipe-state");
var keys = await ctx.StateKeys("list-keys");
```

### Error Handling

Restate automatically retries failed handlers. To signal a non-retryable failure (validation errors,
business rule violations), throw a `TerminalException`:

```csharp
// Non-retryable error -- Restate will NOT retry this invocation
throw new TerminalException("Order not found", 404);

// All other exceptions are retried automatically with exponential backoff
```

### ASP.NET Core Integration

For applications that need full dependency injection:

```csharp
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);

// Restate connects with HTTP/2. Without TLS, Kestrel speaks it only on an endpoint set to Http2.
builder.WebHost.ConfigureKestrel(kestrel =>
    kestrel.ListenAnyIP(9080, listen => listen.Protocols = HttpProtocols.Http2));

builder.Services.AddRestate(opts =>
{
    opts.AddService<GreeterService>();
    opts.AddVirtualObject<CounterObject>();
    opts.AddWorkflow<SignupWorkflow>();
});

builder.Services.AddScoped<IEmailClient, SmtpEmailClient>();

var app = builder.Build();
app.MapRestate();
await app.RunAsync();
```

If the endpoint must stay on HTTP/1.1, register it with
`restate deployments register --use-http1.1 http://localhost:9080`.

### Request Identity Verification

Restate signs the requests it sends to your endpoint. Configure the `publickeyv1_...` keys printed by
`restate-server` on startup, and every request to `/invoke` and `/discover` must then carry a valid
`x-restate-jwt-v1` signature; unsigned or mis-signed requests are rejected with `401 Unauthorized`.
With no keys configured nothing is verified, which is what local development wants.

```csharp
await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .WithIdentityKeys("publickeyv1_F6EnyGehkp5cx8JQcSajjYv282Y2N9zYx7BfNi69gSPh")
    .Build()
    .RunAsync();
```

The same keys are configurable on `RestateOptions` (`AddRestate(opts => opts.WithIdentityKeys(...))`)
and on `RestateLambdaHandler`. See the [request identity guide](docs/guide/request-identity.md).

### Telemetry

The SDK exposes an `ActivitySource` and a `Meter`, both named `Restate.Sdk`. Every invocation gets a
span, and the meter records `restate.sdk.invocations`, `restate.sdk.invocation.duration` and
`restate.sdk.journal.replayed_commands`. Per-operation activities for `Run`, `Call` and `Sleep` are
off by default -- turn them on through `RestateTelemetryOptions`:

```csharp
await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .ConfigureTelemetry(telemetry => telemetry.EnableOperationActivities = true)
    .Build()
    .RunAsync();
```

`ctx.Logger` is replay-aware: it logs while the handler runs for real and stays silent while the
journal replays. See the [telemetry guide](docs/guide/telemetry.md).

### AWS Lambda

Deploy handlers as Lambda functions using the `Restate.Sdk.Lambda` package:

```csharp
using Restate.Sdk;

public class Handler : RestateLambdaHandler
{
    public override void Register()
    {
        Bind<GreeterService>();
        Bind<CounterObject>();
    }
}
```

Configure the Lambda function handler as `YourAssembly::YourNamespace.Handler::FunctionHandler`.
The [Lambda guide](docs/guide/lambda.md) shows the project setup and the registration with Restate.

### NativeAOT

For ahead-of-time compiled deployments with minimal startup time and memory footprint, use
`BuildAot` with the source-generated registration:

```csharp
using System.Text.Json.Serialization;
using Restate.Sdk.Generated;
using Restate.Sdk.Hosting;

await RestateHost.CreateBuilder()
    .BuildAot(services => services.AddRestateGenerated(AppJsonContext.Default))
    .RunAsync();

[JsonSerializable(typeof(GreetRequest))]
[JsonSerializable(typeof(GreetResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class AppJsonContext : JsonSerializerContext;
```

List every type of your own that handlers take, return, store or send. The SDK brings the metadata
for simple types such as `string`, `int`, `bool` and `DateTimeOffset`.

Publish as a self-contained NativeAOT binary:

```bash
dotnet publish -c Release -r linux-x64
```

The source generator emits `AddRestateGenerated()`, which registers every service of the project
without reflection. See the
[NativeAotGreeter](samples/NativeAotGreeter) sample for a complete working example.

> **Tip**: Set `<PublishAot>true</PublishAot>` in your `.csproj` to enable AOT compilation.

### Testing

The `Restate.Sdk.Testing` package provides mock contexts for unit testing handlers without
a running Restate server:

```csharp
using Restate.Sdk.Testing;

var ctx = new MockContext();
var service = new GreeterService();
var result = await service.Greet(ctx, "Alice");
Assert.Equal("Hello, Alice!", result);
```

Mock contexts are available for every context type:

| Mock Class | For |
|------------|-----|
| `MockContext` | Stateless services |
| `MockObjectContext` | Virtual object exclusive handlers |
| `MockSharedObjectContext` | Virtual object shared handlers |
| `MockWorkflowContext` | Workflow run handlers |
| `MockSharedWorkflowContext` | Workflow shared handlers |

Mock context features:

```csharp
// Deterministic time
var ctx = new MockContext();
ctx.CurrentTime = new DateTimeOffset(2024, 6, 15, 12, 0, 0, TimeSpan.Zero);
var now = await ctx.Now(); // returns the configured time

// Setup call results
ctx.SetupCall<string>("GreeterService", "Greet", "Hello!");

// Setup call failures
ctx.SetupCallFailure("GreeterService", "Greet", new TerminalException("fail", 500));

// Register typed clients
ctx.RegisterClient<IGreeterServiceClient>(myMockClient);

// Verify recorded calls, sends, and sleeps
Assert.Single(ctx.Calls);
Assert.Equal("GreeterService", ctx.Calls[0].Service);

// Verify idempotency keys on recorded calls
Assert.Equal("my-key", ctx.Calls[0].IdempotencyKey);

// Verify cancellations
Assert.Single(ctx.Cancellations);
Assert.Equal("inv-123", ctx.Cancellations[0]);
```

#### Integration testing with Testcontainers

`Restate.Sdk.Testing.Containers` runs handlers against a real Restate server in Docker.
`RestateTestHarness.StartAsync` hosts the endpoint, starts a container of the pinned image
(`RestateBuilder.RestateImage`), registers the deployment and exposes an ingress client:

```csharp
using Restate.Sdk.Testing.Containers;

await using var harness = await RestateTestHarness.StartAsync(
    builder => builder.AddService<GreeterService>());

var greeting = await harness.Client
    .Service("GreeterService")
    .Call<string>("Greet", "World");

Assert.Equal("Hello, World!", greeting);
```

Reach for the mock contexts when the handler's own logic is under test, and for the harness when the
runtime's behaviour is -- retries, suspension, state surviving across invocations. See the
[Testcontainers guide](docs/guide/testcontainers.md).

### Interfaces

Context interfaces (`IContext`, `IObjectContext`, etc.) are available for utility methods,
type constraints, and generic programming:

```csharp
// Utility method accepting any context type
public static async Task<string> FormatTimestamp(IContext ctx)
{
    var now = await ctx.Now();
    return now.ToString("O");
}
```

### External Ingress Client

Call Restate services from outside the runtime using `RestateClient`:

```csharp
using Restate.Sdk.Client;

using var client = new RestateClient("http://localhost:8080");

// Call a service handler
var greeting = await client.Service("GreeterService").Call<string>("Greet", "World");

// Call a virtual object
var count = await client.VirtualObject("CounterObject", "my-key").Call<int>("Add", 1);

// Start a workflow
await client.Workflow("SignupWorkflow", "user-1").Call<bool>("Run", "alice@example.com");

// Fire-and-forget with delay (returns invocation ID)
var invocationId = await client.Service("EmailService")
    .Send("SendEmail", request, delay: TimeSpan.FromHours(1));

// Scope and limit key, as from a handler
var quote = await client.Service("PricingService")
    .Call<string>("Quote", request, CallOptions.WithScope("tenant-a", "customer-7"));
await client.Service("EmailService")
    .Send("SendEmail", request, SendOptions.WithScope("tenant-a"));

// Bind the scope once instead of passing it on every call; a per-call scope still wins
var tenant = client.WithScope("tenant-a");
var tenantQuote = await tenant.Service("PricingService").Call<string>("Quote", request);

// Re-attach without having kept the invocation ID: look the target up by name and key
var signup = await client.LookupWorkflow("SignupWorkflow", "user-1");
var result = await client.Attach<bool>(signup.InvocationId);

// ... or by the idempotency key an invocation was submitted with
var email = await client.LookupIdempotentInvocation("EmailService", "SendEmail", "order-1");
var sent = await client.GetOutput<bool>(email.InvocationId);
```

> New in 0.3.0: the scoped ingress paths above and the typed exception below. New in 0.4.0:
> `WithScope` and the two lookups, which require restate-server 1.7 or later. A lookup derives the
> invocation ID from the target rather than reading storage, so it answers for a target that was
> never invoked too; the absence shows up as a 404 on `Attach`. Both lookups also take an optional
> scope, which defaults to the one bound by `WithScope`.

The client addresses the versioned ingress routes (`/restate/call/...`, `/restate/send/...`,
`/restate/scope/{scope}/...`, `/restate/attach/{id}`, `/restate/output/{id}`, `/restate/lookup`),
and escapes every service name, key, handler name, scope and invocation id it puts in a path, so a
virtual-object key such as `a/b c?d` addresses the key rather than a different route.

> On restate-server 1.8 the ingress silently drops every client-supplied `x-restate-*` request
> header except `x-restate-limit-key`, which it reads before the drop. `RestateClient` has no
> per-call header API, so this only affects callers that add such headers themselves — through
> `HttpClient.DefaultRequestHeaders` or a `DelegatingHandler` on the `HttpClient` passed to
> `new RestateClient(httpClient)`.

Cancelling an invocation is the one operation the ingress does not serve: it lives on the admin
API (port 9070 by default). Configure that address and `Cancel` sends
`PATCH {admin}/invocations/{id}/cancel`, which restate-server 1.7 and later serve:

```csharp
using var clientWithAdmin = new RestateClient("http://localhost:8080",
    new RestateClientOptions { AdminAddress = new Uri("http://localhost:9070") });

var pending = await clientWithAdmin.Service("EmailService").Send("SendEmail", request);
await clientWithAdmin.Cancel(pending);
```

The handler's pending operation then fails with a terminal cancellation error, so the invocation
ends in failure instead of returning a result. Without an `AdminAddress`, `Cancel` throws
`InvalidOperationException` rather than sending a request no server version answers.

#### Operating invocations

`Cancel` is the only admin operation the SDK wraps. The other invocation operations restate-server
1.8 serves are `PATCH {admin}/invocations/{id}/{kill|purge|purge-journal|pause|resume|restart-as-new}`;
deployments are removed with `POST {admin}/deployments/bulk-delete` and a body of
`{"deployment_ids": ["..."], "force": true}`. Address them directly on the admin listener:

```bash
curl -X PATCH http://localhost:9070/invocations/<id>/kill
```

`DELETE /invocations/{id}?mode=` still answers, but it is deprecated in favour of the named
operations above. The admin API's
[invocation operations](https://docs.restate.dev/admin-api/invocation/kill-an-invocation) document the
parameters and responses of each one.

Any non-success ingress response throws a `RestateIngressException`:

```csharp
try
{
    var greeting = await client.Service("GreeterService").Call<string>("Greet", "World");
}
catch (RestateIngressException ex)
{
    // ex.StatusCode  — the HTTP status of the ingress response
    // ex.ErrorSource — "ingress" when the ingress itself rejected the request (unknown service,
    //                  bad payload, overload); the invocation when the failure came back from
    //                  the handler. Null on restate-server before 1.7.4, which does not report it.
    // ex.ErrorCode   — the Restate error code, or null when the server did not report one
    // ex.Message     — the server's error message, or the raw response body
    logger.LogError(ex, "Ingress call failed from {Source}", ex.ErrorSource ?? "unknown");
}
```

It derives from `HttpRequestException`, so existing `catch (HttpRequestException)` blocks keep
working. See the [ingress client errors guide](docs/guide/ingress-errors.md) for what each property
reports, and for the failures the client raises before a request is made.

Reflection-based overloads use camelCase JSON by default. To match an endpoint with different
JSON conventions, configure the client explicitly:

```csharp
using System.Text.Json;

var options = new RestateClientOptions
{
    JsonSerializerOptions = JsonSerializerOptions.Default
};
using var defaultJsonClient = new RestateClient("http://localhost:8080", options);
```

## Samples

The [`samples/`](samples/) directory contains complete working examples:

| Sample | Port | Demonstrates |
|--------|------|--------------|
| [Greeter](samples/Greeter) | 9080 | Service basics, `ctx.Run()`, `ctx.Sleep()` |
| [Counter](samples/Counter) | 9081 | Virtual object state, `StateKey<T>`, shared handlers |
| [TicketReservation](samples/TicketReservation) | 9082 | State machines, delayed sends, cross-service calls |
| [SignupWorkflow](samples/SignupWorkflow) | 9084 | Workflows, durable promises, awakeables |
| [NativeAotGreeter](samples/NativeAotGreeter) | 9085 | NativeAOT publishing, `BuildAot()`, source-generated registration |
| [Saga](samples/Saga) | 9086 | Saga/compensation pattern, `RetryPolicy`, cross-service orchestration |
| [FanOut](samples/FanOut) | 9087 | Fan-out/fan-in, `RunAsync` + `All`/`Race` combinators |
| [NativeAotCounter](samples/NativeAotCounter) | 9088 | Virtual object state under NativeAOT, `JsonSerializerContext` wiring |
| [NativeAotSaga](samples/NativeAotSaga) | 9089 | Saga/compensation pattern under NativeAOT |
| [ScopedClient](samples/ScopedClient) | 9090 | Scope and limit key, scope-bound `RestateClient`, `RestateIngressException` |

Run any sample:

```bash
cd samples/Greeter
dotnet run
```

<a id="versions"></a>

## Compatibility

| SDK Version | Restate Server | Protocol | .NET |
|-------------|----------------|----------|------|
| 0.1.0-alpha.1 | 1.6.0+ | v5 - v6 | .NET 10.0 |
| 0.1.0-alpha.2 | 1.6.0+ | v5 - v6 | .NET 10.0 |
| 0.1.0-alpha.3 | 1.6.0+ | v5 - v6 | .NET 10.0 |
| 0.1.0-alpha.4 | 1.6.0+ | v5 - v6 | .NET 10.0 |
| 0.1.0-alpha.5 | 1.6.0+ | v5 - v6 | .NET 10.0 |
| 0.2.0 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.2.1 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.3.0 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.3.1 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.4.0 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.4.1 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.4.2 | 1.6.0+ | v5 - v7 | .NET 10.0 |
| 0.5.0 | 1.7.0+ | v5 - v7 | .NET 10.0 | <!-- x-release-please-version -->

The last row always names the current release and the release tooling keeps it there;
rows for earlier releases are added by hand when a release is cut.

The protocol version is negotiated per invocation from the request content type, so the SDK and the
server settle on the highest version both support; v5 is the floor. The minimum server version is
1.7 because `RestateClient` uses ingress routes that restate-server 1.6 answers with 404. 0.3.0 was
the first release to carry scope and limit key, signals, and `RestateIngressException`; 0.4.0 adds
the unnamed signal handle, entry names on state operations, and the ingress lookups with their
scope-bound client. 0.4.1 changed only the registry the tests and the Testcontainers harness pull
the server image from, not any SDK behaviour. Everything else documented here is in 0.2.1.

Individual features can need a newer server than that minimum. Scope and limit key are protocol v7
fields, so a handler that sets either on a stream the server negotiated below v7 fails the call with
an `ArgumentException` instead of losing the flow control silently; the server has to negotiate v7
for them (restate-server 1.8 does by default, 1.7 only with v7 enabled). On the ingress client they
are carried in the request instead, so no negotiation applies -- but the scoped ingress routes and
the lookups need restate-server 1.7 or later. One feature degrades rather than fails against older
servers: `RestateIngressException.ErrorSource` and `ErrorCode` are only reported by restate-server
1.7.4 and newer.

The SDK rejects any single protocol message over 128 MiB, four times the server's default limit. This
matters in two cases: a server whose `message-size-limit` was raised above that, and restate-server
1.6, which sends all of an object's state in one message. An object with more than 128 MiB of state
needs restate-server 1.7 or later, which sends part of it and lets the SDK fetch the rest.

The SDK is tested against restate-server 1.8, the version `docker-compose.yml` pins for CI and the
Testcontainers harness.

## Contributing

Contributions are welcome. Whether feature requests, bug reports, or pull requests, all contributions are appreciated.

### Building from source

```bash
dotnet build
dotnet test
```

### Running specific tests

```bash
dotnet test test/Restate.Sdk.Tests --filter "FullyQualifiedName~ProtobufParser"
dotnet test test/Restate.Sdk.Generators.Tests
```

### Code formatting

The CI pipeline enforces consistent formatting. Check locally before pushing:

```bash
dotnet format --verify-no-changes
```

### CI

Every pull request runs five required checks:
- **Build & Test** (`ci.yml`) -- builds in Release mode, runs all tests with coverage, packs the
  NuGet packages and verifies the source generator is bundled
- **Format Check** (`ci.yml`) -- verifies `dotnet format --verify-no-changes` compliance
- **Integration Test** (`ci.yml`) -- runs after `Build & Test`: starts a real Restate server in
  Docker and drives the samples end to end, including the Native AOT builds and request identity
- **analyze** (`codeql.yml`) -- CodeQL security analysis for C#
- **Validate PR title** (`pr-title.yml`) -- enforces the Conventional Commits title

`docs.yml` builds the docfx site and publishes it to GitHub Pages on pushes to `main`.

## License

MIT
