# Client

`RestateClient` calls your handlers from any .NET program: a web app, a job, a test. It talks to the ingress of Restate, port 8080 by default. It needs Restate 1.7 or later, because older servers do not have its routes.

The program needs the ASP.NET Core runtime, also when it is a console app. In a container, use the image `mcr.microsoft.com/dotnet/aspnet`. On `mcr.microsoft.com/dotnet/runtime` it does not start.

## Create it

Create one client and keep it. In an app, register it as a singleton. The examples with `WebApplication` need a web project (`dotnet new web`), and the types are on [this page](example-services.md).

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

A workflow refuses an idempotency key with status 400. It runs once for each workflow key, so [get its result by that key](#get-a-result-later) instead of calling it again. A second call throws with status 409.

`CallOptions` and `SendOptions` also carry a [scope and a limit key](scope-and-limit-key.md).

### Call a handler without an input

Leave the request out. To pass options, write `request: null` before them, with the name:

```csharp fragment
var report = await client.Service("ReportService").Call<string>("Create");

var once = await client.Service("ReportService")
    .Call<string>("Create", request: null, CallOptions.WithIdempotencyKey("report-1"));
await client.Service("ReportService")
    .Send("Create", request: null, SendOptions.AfterDelay(TimeSpan.FromHours(1)));
```

Without the name, C# reads the `null` of a `Call` as another parameter, and the call throws an `ArgumentNullException`.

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
- `LookupWorkflow` finds a workflow by its key. `LookupIdempotentInvocation("PricingService", "Quote", "order-123")` finds an invocation by its idempotency key. Both also answer for one that was never started. `Attach` and `GetOutput` then throw with status 404.

## Cancel

Restate cancels through its admin API, port 9070 by default. So the client needs that address too.

```csharp
using Restate.Sdk.Client;

using var client = new RestateClient("http://localhost:8080",
    new RestateClientOptions { AdminAddress = new Uri("http://localhost:9070") });

var invocationId = await client.Service("GreeterService").Send("Greet", "World");
await client.Cancel(invocationId);
```

The handler can undo its work first: see [Errors](errors.md#cancel). To do more, use the Restate UI or the [admin API](https://docs.restate.dev/admin-api/invocation/kill-an-invocation): send a `PATCH` request to `http://localhost:9070/invocations/{id}/kill`, or with `cancel`, `pause`, `resume`, `restart-as-new` or `purge` in place of `kill`.

## Answer an awakeable

A handler can wait for a value from outside and give you an id for it: see [Awakeable](durable-building-blocks.md#awakeable).

```csharp fragment
var id = "sign_1wDgqCTNeOsbQ4yiLjGMJqRqbvo0S7akrAAAAEQ";

await client.ResolveSignal(id, "granted");
await client.RejectSignal(id, "not approved");
```

Only the first answer to an awakeable counts.

## Errors

When the handler fails or Restate answers with an error status, the client throws a `RestateIngressException`. It derives from `HttpRequestException`.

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
| `StatusCode` | The HTTP status. For an error of the handler, the code of its `TerminalException`. Do not use a code from 200 to 299 there: with a server before 1.7.4, the client takes the error for a result |
| `Message` | The message of the handler or of Restate. If the answer is not from Restate, for example from a gateway, the first 2000 characters of its text |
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

- `HttpRequestException`: the client could not connect, or the connection broke before the answer. It tries to connect for 10 seconds, unless you use your own `HttpClient`. If the connection broke, the invocation may have started, so repeat the call only if it has an idempotency key. For a workflow, [get the result by its key](#get-a-result-later).
- `TaskCanceledException`: your token was cancelled, or the time limit of your own `HttpClient` has passed. It is not an `HttpRequestException`, so catch it separately.
- `JsonException`: the result is not JSON, or does not fit the type you asked for.
- `InvalidOperationException`: `Cancel` without an `AdminAddress`, or an `HttpClient` without a `BaseAddress`.
- `ArgumentException`: the client refused a value and sent nothing. A limit key needs a scope, and these values are not allowed:

| Value | Not allowed |
|---|---|
| Name of a service or handler, key, invocation id | Empty, `.` or `..` |
| Scope | `.` or `..` |
| Limit key | Not printable ASCII |
| Idempotency key, also in a lookup | Empty, with spaces around it, or not printable ASCII |
| Delay | Negative, or longer than until the end of the year 9999 |
| Id of an awakeable | Empty, or with a character other than a letter, a digit, `-`, `_` or `=` |
| Request, or value for an awakeable | `CallOptions`, `SendOptions` or a `CancellationToken` |

An address cannot contain `.` or `..` as a key, so only a handler can call an object with such a key. Other special characters are allowed: the client escapes a name or key such as `a/b c?d` in the address. For a scope and a limit key, Restate [allows fewer characters](scope-and-limit-key.md#allowed-values).

The [ScopedClient sample](https://github.com/BeshoyHindy/restate-sdk-dotnet/tree/main/samples/ScopedClient) prints these properties for an error of a handler and for one of Restate.

## JSON

The client writes and reads JSON with camel-case names, like your handlers do by default. If your service has [other settings](durable-building-blocks.md#json), give the client the same ones.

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
- **With HTTP/2, allow more than one connection.** If you set `DefaultRequestVersion` to 2.0, all requests share one connection. Restate 1.8 takes 200 on it. When so many calls wait for their result, every other request waits too, also a `Send`. Give the client an `HttpClient` with `new SocketsHttpHandler { EnableMultipleHttp2Connections = true }`.
- **For Restate Cloud**, use the ingress URL of your environment as the `BaseAddress`. Send an [API key](https://docs.restate.dev/cloud/api-keys) with the role "Invoke services": `http.DefaultRequestHeaders.Add("Authorization", $"Bearer {key}")`. This role cannot use `Cancel`.
- **Do not start a header with `x-restate-`.** Restate 1.8 drops every such header, except the limit key that the client sends itself.
- **`Cancel` sends your headers to the admin address too**, also an `Authorization` header that is meant for the ingress. If somebody else runs that address, cancel with a second client that has its own `HttpClient`.
- **Remove the standard resilience handler.** It sends a request again when it fails or takes longer than 10 seconds, and gives up after 30 seconds. Without an idempotency key, each request starts another invocation, also when the handler itself has failed. The service defaults of Aspire add it to every `HttpClient`, and so does `ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler())`. To remove it from this client, call `.RemoveAllResilienceHandlers()` on the result of `AddHttpClient<RestateClient>(...)`. That needs version 9.2 or later of the package `Microsoft.Extensions.Http.Resilience`. The method is experimental, so the file also needs the line `#pragma warning disable EXTEXP0001`.

A client made this way ignores `RestateClientOptions`, even if you register them: it has no admin address and uses the default JSON settings. To pass options, create the client yourself. Create the options only once, because the lambda runs for every new client.

```csharp
using Restate.Sdk.Client;

var options = new RestateClientOptions { AdminAddress = new Uri("http://localhost:9070") };

var builder = WebApplication.CreateBuilder(args);
builder.Services
    .AddHttpClient("restate", http =>
    {
        http.BaseAddress = new Uri("http://localhost:8080");
        http.Timeout = Timeout.InfiniteTimeSpan;
    })
    .AddTypedClient(http => new RestateClient(http, options));
```

## Without the client

Any HTTP program can use the same routes of the ingress. Send the request as JSON, with the header `content-type: application/json`. For a handler without an input, send neither a body nor this header: Restate refuses them with status 400.

| To | Request |
|---|---|
| Call a service | `POST /restate/call/PricingService/Quote` |
| Call a virtual object or a workflow | `POST /restate/call/CounterObject/my-counter/Add` |
| Send | `send` in place of `call`. To start later, add `?delay=1500ms` |
| Use a scope | `POST /restate/scope/pricing/call/PricingService/Quote` |
| Wait for the result | `GET /restate/attach/{invocation id}` |
| Get the result without waiting | `GET /restate/output/{invocation id}` |
| Find a workflow | `POST /restate/lookup` with `{"target":"workflow","workflowName":"SignupWorkflow","workflowKey":"alice"}` |
| Find an invocation by its idempotency key | `POST /restate/lookup` with `{"target":"idempotentInvocation","service":"PricingService","handler":"Quote","idempotencyKey":"order-123"}` |
| Answer an awakeable | `POST /restate/awakeables/{id}/resolve`, or `/reject` with the reason as plain text |

- The header `idempotency-key` sets the idempotency key, and `x-restate-limit-key` the limit key. A limit key needs a scope.
- The answer to a send or a lookup is JSON with the `invocationId`.
- In a lookup, add `key` for a virtual object, and `scope` if the invocation has one.
- Escape names, keys and scopes: the key `a/b` becomes `a%2Fb`.
- An error is JSON with `message` and `code`. The header `x-restate-error-source` has the `ErrorSource`.
