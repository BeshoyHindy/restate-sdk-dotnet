# Getting Started

## Prerequisites

* .NET 10.0 SDK or later
* [Restate Server](https://restate.dev/get-restate/) or [Restate CLI](https://docs.restate.dev/develop/local_dev/)

  Alternatively, use the Docker Compose file included in the repository:

  ```bash
  docker compose up -d
  ```

## Install

```bash
dotnet add package Restate.Sdk
```

Optional packages:

```bash
dotnet add package Restate.Sdk.Testing   # Mock contexts for unit testing
dotnet add package Restate.Sdk.Lambda    # AWS Lambda adapter
```

> The Roslyn source generator is bundled with `Restate.Sdk` — typed clients and service
> definitions are generated automatically at compile time. No additional packages needed.

## Quick Start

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

The service logs a warning that request identity verification is disabled. That is expected when you
run locally. Before you deploy, see [Request identity](request-identity.md).

Invoke the service:

```bash
curl -X POST http://localhost:8080/GreeterService/Greet \
  -H 'content-type: application/json' \
  -d '"World"'
```

## Error Handling

Restate automatically retries failed handlers. To signal a non-retryable failure (validation
errors, business rule violations), throw a `TerminalException`:

```csharp
// Non-retryable error -- Restate will NOT retry this invocation
throw new TerminalException("Order not found", 404);

// All other exceptions are retried automatically with exponential backoff
```

## ASP.NET Core Integration

For applications that need full dependency injection:

```csharp
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);

// Restate connects with HTTP/2. Without TLS, Kestrel speaks it only on an endpoint set to Http2.
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ListenAnyIP(9080, listen => listen.Protocols = HttpProtocols.Http2);

    // Ping idle connections, or Kestrel never learns that the network dropped one silently.
    kestrel.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
});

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

`MapRestate` lifts Kestrel's minimum data rate and maximum body size for invocations, because a
handler may wait for minutes and a journal may be large. Your other routes keep both limits. If the
endpoint is reachable by others than Restate, configure [request identity](request-identity.md):
unsigned requests are then refused before the limits are lifted.

## External Ingress Client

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
```

A handler that returns nothing, or null, has an empty result. `Call`, `Attach` and `GetOutput` return
`null` for it. When the result type cannot be null, such as `int`, they throw a `JsonException`.

`Call` and `Attach` wait until the invocation ends, however long that takes. To limit the wait, pass a
`CancellationToken`: cancelling it ends the wait, not the invocation. A gateway in front of the
ingress may still cut a long call; use `Send` there and read the result later with `GetOutput`.

An `HttpClient` that you pass to `new RestateClient(httpClient)` keeps its own `Timeout`, which is
100 seconds by default. Set it to `Timeout.InfiniteTimeSpan` to wait longer.

With dependency injection, register one client for the app:

```csharp
builder.Services.AddSingleton(_ => new RestateClient("http://localhost:8080"));
```

To add your own headers or message handlers, let `AddHttpClient` create it instead:

```csharp
builder.Services.AddHttpClient<RestateClient>(http =>
{
    http.BaseAddress = new Uri("http://localhost:8080");
    http.Timeout = Timeout.InfiniteTimeSpan;
});
```

A client made this way has no `RestateClientOptions`, even when you register them as a service: no
admin address for `Cancel`, and the default JSON options. To pass options, create the client yourself:

```csharp
builder.Services
    .AddHttpClient("restate", http =>
    {
        http.BaseAddress = new Uri("http://localhost:8080");
        http.Timeout = Timeout.InfiniteTimeSpan;
    })
    .AddTypedClient(http => new RestateClient(http, new RestateClientOptions
    {
        AdminAddress = new Uri("http://localhost:9070")
    }));
```

The client addresses the versioned ingress routes (`/restate/call/...`, `/restate/send/...`,
`/restate/scope/{scope}/...`, `/restate/attach/{id}`, `/restate/output/{id}`), and escapes every
service name, key, handler name, scope and invocation id it puts in a path, so a
virtual-object key such as `a/b c?d` addresses the key rather than a different route.

An ingress behind a gateway can have a path in its address, which the client keeps:
`new RestateClient("http://gateway/restate-ingress")` calls
`http://gateway/restate-ingress/restate/call/...`.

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

## Next Steps

- [Service Types](service-types.md) — pick between Service, Virtual Object, and Workflow
- [Durable Building Blocks](durable-building-blocks.md) — the full `Context` API
