# Client

`RestateClient` calls your handlers from any .NET program: a web app, a job, a test. It talks to the ingress of Restate, port 8080 by default. It needs Restate 1.7 or later, because older servers do not have its routes.

## Create it

Create one client and keep it. In an app, register it as a singleton.

```csharp
using Restate.Sdk.Client;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(new RestateClient("http://localhost:8080"));

var app = builder.Build();
app.MapGet("/greet/{name}", (string name, RestateClient client, CancellationToken stop) =>
    client.Service("GreeterService").Call<string>("Greet", name, stop));
await app.RunAsync();
```

To add headers or message handlers, [use your own `HttpClient`](#use-your-own-httpclient).

If a gateway serves the ingress under a path, put the path in the address. A client for `http://gateway/restate-ingress` calls `http://gateway/restate-ingress/restate/call/...`.

## Call and send

`Call` waits for the result. `Send` starts the invocation and returns its id.

```csharp fragment
var greeting = await client.Service("GreeterService").Call<string>("Greet", "World");
var count = await client.VirtualObject("CounterObject", "my-counter").Call<int>("Add", 1);

var email = new EmailRequest("alice@example.com", "Welcome", "Hello, Alice!");
var invocationId = await client.Service("EmailService").Send("SendEmail", email);
await client.Service("EmailService").Send("SendEmail", email, delay: TimeSpan.FromHours(1));
```

A handler that returns nothing, or null, gives you null. If the result type cannot be null, such as `int`, the call throws a `JsonException`.

With an idempotency key you can safely repeat a call: Restate starts one invocation and gives each caller its result. The key must be printable ASCII, without spaces around it.

```csharp fragment
var request = new QuoteRequest("tenant-a", "widget", 2);

var quote = await client.Service("PricingService")
    .Call<QuoteReply>("Quote", request, CallOptions.WithIdempotencyKey("order-123"));
```

`CallOptions` and `SendOptions` also carry a [scope and a limit key](scope-and-limit-key.md).

### Limit the wait

`Call` and `Attach` wait until the invocation ends, even if that takes days. To stop earlier, pass a `CancellationToken`. When it is cancelled, the call throws a `TaskCanceledException`, and the invocation goes on.

A gateway in front of Restate can cut a long call. Use `Send` there, and [get the result later](#get-a-result-later).

## Get a result later

Start long work with `Send`, and ask for the result when you need it.

```csharp fragment
await client.Workflow("SignupWorkflow", "alice").Send("Run", new SignupRequest("alice@example.com", "Alice"));

var signup = await client.LookupWorkflow("SignupWorkflow", "alice");
var verified = await client.Attach<bool>(signup.InvocationId);
```

- `Attach` waits for the end of the invocation.
- `GetOutput` does not wait. While the invocation runs, it throws a `RestateIngressException` with status 470.
- An empty result is null, as with `Call`.
- `LookupWorkflow` finds a workflow by its key, and `LookupIdempotentInvocation` finds an invocation by its idempotency key. Both also answer for one that was never started. `Attach` and `GetOutput` then throw with status 404.

## Cancel

Restate cancels through its admin API, port 9070 by default. So the client needs that address too.

```csharp
using Restate.Sdk.Client;

using var client = new RestateClient("http://localhost:8080",
    new RestateClientOptions { AdminAddress = new Uri("http://localhost:9070") });

var invocationId = await client.Service("GreeterService").Send("Greet", "World");
await client.Cancel(invocationId);
```

The handler can undo its work first: see [Errors](errors.md#cancel). To kill, pause, resume or delete an invocation, use the [admin API](https://docs.restate.dev/admin-api/invocation/kill-an-invocation) or the Restate UI.

## Answer an awakeable

A handler can wait for a value from outside and give you an id for it: see [Awakeable](durable-building-blocks.md#awakeable).

```csharp fragment
var id = "sign_1wDgqCTNeOsbQ4yiLjGMJqRqbvo0S7akrAAAAEQ";

await client.ResolveSignal(id, "granted");
await client.RejectSignal(id, "not approved");
```

Only the first answer to an awakeable counts.

## Errors

When Restate answers with an error status, the client throws a `RestateIngressException`. It derives from `HttpRequestException`.

```csharp fragment
try
{
    await client.Service("GreeterService").Call<string>("Greet", "World");
}
catch (RestateIngressException error)
{
    // The source is "invocation" if the handler threw a TerminalException.
    Console.WriteLine($"{(int?)error.StatusCode} from {error.ErrorSource ?? "unknown"}: {error.Message}");
}
```

| Property | Content |
|---|---|
| `StatusCode` | The HTTP status. For an error of the handler, the code of its `TerminalException` |
| `Message` | The message of the handler or of Restate |
| `ErrorSource` | `invocation` if the handler failed, `ingress` if Restate refused the request, null if the server does not say. Servers before 1.7.4 do not |
| `ErrorCode` | The code in the body of the answer. Restate 1.8 repeats the HTTP status there |

A typical answer for a service that is not registered:

| Property | Value |
|---|---|
| `StatusCode` | `NotFound` |
| `Message` | `service 'GreeterService' not found, make sure to register the service before calling it.` |
| `ErrorSource` | `ingress` |
| `ErrorCode` | `404` |

These errors do not come from Restate, and have other types:

- `HttpRequestException`: the client could not connect, or the connection broke before the answer. In the second case the invocation may have started, so repeat the call only if it has an idempotency key.
- `TaskCanceledException`: your token was cancelled, or the time limit of your own `HttpClient` has passed. It is not an `HttpRequestException`, so catch it separately.
- `JsonException`: the result is not JSON, or does not fit the type you asked for.
- `InvalidOperationException`: `Cancel` without an `AdminAddress`, or an `HttpClient` without a `BaseAddress`.
- `ArgumentException`: the client refused a value and sent nothing. A limit key needs a scope, and these values are not allowed:

| Value | Not allowed |
|---|---|
| Name of a service or handler, key, invocation id | Empty, `.` or `..` |
| Scope | `.` or `..` |
| Idempotency key, also in a lookup | Empty, with spaces around it, or not printable ASCII |
| Id of an awakeable | Empty, or with a character other than a letter, a digit, `-`, `_` or `=` |

An address cannot contain `.` or `..` as a key, so only a handler can call an object with such a key.

## JSON

The client writes and reads JSON with camel-case names, like your handlers do by default. To match a service with other settings, set them on the client.

```csharp fragment
var options = new RestateClientOptions { JsonSerializerOptions = System.Text.Json.JsonSerializerOptions.Default };
using var other = new RestateClient("http://localhost:8080", options);
```

## Use your own HttpClient

`AddHttpClient` creates the client with your headers and message handlers.

```csharp
using Restate.Sdk.Client;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient<RestateClient>(http =>
{
    http.BaseAddress = new Uri("http://localhost:8080");
    http.Timeout = Timeout.InfiniteTimeSpan;
    http.DefaultRequestHeaders.Add("x-tenant", "tenant-a");
});
```

- **Set the `Timeout`.** An `HttpClient` stops waiting after 100 seconds by default. That also ends a call to a handler that takes longer.
- **Do not start a header with `x-restate-`.** Restate 1.8 drops every such header, except the limit key that the client sends itself.

A client made this way ignores `RestateClientOptions`, even if you register them: it has no admin address and uses the default JSON settings. To pass options, create the client yourself.

```csharp
using Restate.Sdk.Client;

var builder = WebApplication.CreateBuilder(args);
builder.Services
    .AddHttpClient("restate", http =>
    {
        http.BaseAddress = new Uri("http://localhost:8080");
        http.Timeout = Timeout.InfiniteTimeSpan;
    })
    .AddTypedClient(http => new RestateClient(http,
        new RestateClientOptions { AdminAddress = new Uri("http://localhost:9070") }));
```
