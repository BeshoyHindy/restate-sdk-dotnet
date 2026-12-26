# Durable building blocks

A handler does its work through its context. Restate stores the result of each operation in the journal of the invocation. When Restate runs the handler again, the finished operations return their stored results, and the handler goes on where it stopped.

Use a context, and the futures it gives you, from one thread at a time. Do not use `Task.WhenAll` or `Task.WhenAny` on them: that changes the order of the journal. Use the [combinators](#futures).

The services and types in the examples are on [this page](example-services.md).

## Run a step

`Run` executes your code and stores its result.

```csharp fragment
var http = new HttpClient();

var page = await ctx.Run("load page", () => http.GetStringAsync("https://example.com"));
var machine = await ctx.Run("read machine name", () => Environment.MachineName);
```

Your code returns a value, a `Task` or a `ValueTask`. On the attempt that runs your code you get the object it returned. On later attempts you get a copy, read from the journal as [JSON](#json). A record of simple values survives this, such as numbers, text, dates and lists. With other types, later attempts can go on with another value, and nothing reports it:

- Properties are stored, also when they are null. Public fields are not, and a property with `private set` gets its initial value when it is read.
- `object` comes back as a `JsonElement`, and a `Stack<T>` in reverse order.
- A value tuple works: `(42, "order")` is stored as `{"item1":42,"item2":"order"}`.

The overload with a parameter gives your code a cancellation token and a logger. They come from the [`IRunContext`](../api/Restate.Sdk.IRunContext.yml).

```csharp fragment
var http = new HttpClient();

var page = await ctx.Run("load page", run => http.GetStringAsync("https://example.com", run.CancellationToken));
```

To limit the retries of a step, pass a `RetryPolicy`: see [Errors](errors.md#limit-the-retries-of-a-step).

**Take ids and idempotency keys from [`ctx.Random`](#random-values-time-and-logs), not from an earlier step.** `Run` returns when your code has ended, before Restate confirms that it has stored the result. If the connection breaks at that moment, the next step can have run already. The next attempt then runs both again, and the first one returns another id.

**Do not use `ctx` inside the code of a step**, for example to send a message. Later attempts do not run that code, so the journal no longer matches, and the invocation fails on every attempt with error 570. Send before or after the step.

## Call another handler

The source generator in `Restate.Sdk` writes a typed client for each service in your project and in the projects you reference: `IGreeterServiceClient` for a class `GreeterService`.

```csharp fragment
var greeting = await ctx.ServiceClient<IGreeterServiceClient>().GreetAsync("Alice");
var count = await ctx.ObjectClient<ICounterObjectClient>("my-counter").AddAsync(1);
var verified = await ctx.WorkflowClient<ISignupWorkflowClient>("alice").RunAsync(new SignupRequest("alice@example.com", "Alice"));
```

For any other service, use the names.

```csharp fragment
var request = new QuoteRequest("tenant-a", "widget", 2);

var quote = await ctx.Call<QuoteReply>("PricingService", "Quote", request);
var count = await ctx.Call<int>("CounterObject", "my-counter", "Add", 1);
```

**If the request is a string**, write both type arguments, and pass a key by its name. With one type argument, C# reads three strings as service, key and handler, and Restate looks for the wrong handler.

```csharp fragment
var greeting = await ctx.Call<string, string>("GreeterService", "Greet", "Alice");
var entry = await ctx.Call<string, string>("JournalObject", "Append", "a line", key: "journal-1");
```

A handler that returns nothing, or null, gives you null. If you ask for an `int`, you get 0, so ask for `int?` when that makes a difference.

`CallOptions` adds an idempotency key: two calls with the same key start one invocation. It also carries a [scope and a limit key](scope-and-limit-key.md).

```csharp fragment
var quote = await ctx.Call<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-a", "widget", 2),
    CallOptions.WithIdempotencyKey("order-123"));
```

## Send a message

A send starts an invocation and does not wait for its result. A delay can be days long, and it survives restarts.

```csharp fragment
var request = new EmailRequest("alice@example.com", "Welcome", "Hello, Alice!");

var sent = await ctx.Send("EmailService", "SendEmail", request);
_ = ctx.Send("EmailService", "SendEmail", request, delay: TimeSpan.FromHours(1));
_ = ctx.ServiceSendClient<IEmailServiceSendClient>().SendEmailSend(request);
_ = ctx.ObjectSendClient<ICounterObjectSendClient>("my-counter").AddSend(1);
_ = ctx.WorkflowSendClient<ISignupWorkflowSendClient>("alice").RunSend(new SignupRequest("alice@example.com", "Alice"));

// If the request is a string, write its type.
_ = ctx.Send<string>("GreeterService", "Greet", "Alice");
```

**Use `await` only if you need the id of the new invocation.** It waits until Restate has assigned the id. That takes a round trip for each send, and on AWS Lambda a new attempt. With `_ =` the message goes out too, also when the send is the last thing that the handler does. If Restate refuses it, for example because the service is not registered, Restate retries the handler in both cases. If your analyzer reports CA2012, add `.AsTask()` to the send.

`sent.InvocationId` identifies the new invocation. With it, a handler can cancel the invocation, wait for its result, or ask for the result without waiting.

```csharp fragment
var sent = await ctx.Send("CounterObject", "my-counter", "Add", 1);

var ready = await ctx.GetOutput<int?>(sent.InvocationId);
var result = await ctx.Attach<int>(sent.InvocationId);
await ctx.CancelInvocation(sent.InvocationId);
```

`GetOutput` returns null while the invocation runs. Ask for a type that can be null: `GetOutput<int>` returns 0 then. A handler that has ended without a value gives null too. To tell the two apart, let it return a value.

## Wait

```csharp fragment
await ctx.Sleep(TimeSpan.FromDays(1));
```

The Restate server keeps the time, so the sleep survives a restart of your service.

While a handler waits, Restate can suspend it: the attempt ends, and a new attempt starts when the wait is over. On AWS Lambda every wait does this. Over HTTP, only a wait that is longer than the [`InactivityTimeout`](service-types.md#options-of-a-handler) does. The `catch` and `finally` blocks of your handler then run before the work is done: see [Cleanup code](errors.md#cleanup-code).

## Keep state

Virtual objects and workflows keep values per key.

```csharp
using Restate.Sdk;

[VirtualObject]
public class CartObject
{
    private static readonly StateKey<List<string>> Items = new("items");

    [Handler]
    public async Task<int> AddItem(ObjectContext ctx, string item)
    {
        var items = await ctx.Get(Items) ?? [];
        items.Add(item);
        ctx.Set(Items, items);
        return items.Count;
    }

    [Handler]
    public Task Empty(ObjectContext ctx)
    {
        ctx.Clear("items");
        return Task.CompletedTask;
    }
}
```

`ctx.ClearAll()` deletes all values of the key, and `ctx.StateKeys()` lists their names. The SDK sends a new value to Restate at the latest when the handler waits for Restate or ends. Until then a shared handler reads the old value.

Each state operation takes a name as its last argument, for example `ctx.Get(Items, "load items")`. The Restate UI shows it. It changes nothing else.

## Wait for the outside world

### Awakeable

An awakeable is a value that another system supplies. Give its id to that system, and wait.

```csharp fragment
var approval = ctx.Awakeable<string>();
await ctx.Run("ask for approval", () => Console.Out.WriteLineAsync($"Please answer to {approval.Id}"));

var answer = await approval.Value;
```

A program answers with the [client](client.md#answer-an-awakeable), another handler with `ctx.ResolveAwakeable(id, value)` or `ctx.RejectAwakeable(id, reason)`. After a reject, the wait throws a `TerminalException` with the reason. Only the first answer counts.

### Signal

A signal is a value that another handler sends to a running invocation. Both sides agree on a name, so there is no id to pass on.

```csharp fragment
var decision = await ctx.Signal<string>("approval").GetResult();
```

The other handler needs the invocation id of the waiting one.

```csharp fragment
var review = await ctx.Send("ReviewService", "Review", 42);

await review.ResolveSignal(ctx, "approval", "granted");
await review.RejectSignal(ctx, "approval", "not approved");
```

`ctx.Signal<T>()` without a name returns a `SignalHandle<T>` with an `Index`. Pass the index and `ctx.InvocationId` to the other handler in the request of a call or a send. That handler answers with `ctx.ResolveSignal(id, index, value)` or `ctx.RejectSignal(id, index, reason)`. Here too, only the first answer counts.

A program outside Restate cannot answer a named signal with the client. Use an awakeable for that.

> [!WARNING]
> Use each signal name once in an invocation. If a named signal is sent twice, or if the handler waits for the same name again, for example in a loop, a later attempt can read another value. For a second signal take another name, such as `approval-2`.

> [!IMPORTANT]
> Send a signal only when the waiting invocation has started. Restate drops it if the invocation still waits for its delay or for its turn on a virtual object, and the handler then waits forever. From Restate 1.8.1 on, the operator can switch on `experimental-enable-preflight-signal-recording`, and Restate then keeps the signal until the invocation starts. All nodes need 1.8.1 or later first, and the cluster then cannot go back to an older version.

### Promise

A workflow can wait for a promise that one of its shared handlers resolves. See the example in [Service types](service-types.md#workflow). `ctx.PeekPromise<T>(name)` reads it without waiting, and `ctx.RejectPromise(name, reason)` makes the wait throw a `TerminalException`.

Only the first answer to a promise counts. Restate drops a later one, and the handler that sent it gets no error. To see which answer counts, call `PeekPromise` after yours. For a rejected promise it throws the `TerminalException`.

## Futures

A future starts an operation without waiting for it. `GetResult()` waits for its result.

```csharp fragment
var pending = ctx.CallFuture<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-a", "widget", 1));
await ctx.Run("write note", () => Console.Out.WriteLineAsync("asked for a quote"));

QuoteReply quote = await pending.GetResult();
```

The combinators wait for several futures.

```csharp fragment
var first = ctx.CallFuture<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-a", "widget", 1));
var second = ctx.CallFuture<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-a", "gadget", 1));

QuoteReply[] quotes = await ctx.All(first, second);
```

| Method | Waits for | If a future fails |
|---|---|---|
| `All` | Every future | Throws the first failure at once. The other operations go on |
| `Race` | The first future that ends | Throws, if that one failed |
| `Any` | The first future that succeeds | Goes on; throws `AggregateException` when all have failed |
| `AllSettled` | Every future | Gives you each result or error |
| `WaitAll` | Each future in turn | Hands you the future and its error |

`ctx.RunAsync(name, action)` is `Run` as a future. Await it before the handler returns: the result of code that still runs at that moment is lost.

Before Restate suspends an invocation, every `Run` and `RunAsync` that still runs ends, and its result is stored. So a step must end on its own:

- Give slow code a time limit. Once the request from Restate has ended, which on AWS Lambda is from the start, the handler sees no other result until the step ends.
- Do not write a step that ends only when the handler goes on, such as one that the handler cancels after a call. It keeps the attempt open until Restate or AWS Lambda stops it.

Code that has not ended when the attempt is stopped, for example shortly before an AWS Lambda function times out, runs again in the next attempt.

A `RunAsync` counts as failed only when its action throws a `TerminalException`. With any other exception, the method that takes that future ends the attempt, and Restate retries the handler. This holds for all five methods.

> [!WARNING]
> Avoid a `Race`, `Any` or `WaitAll` over a `RunAsync` together with a call, a timer, an awakeable or a signal. When both end at almost the same moment, a later attempt can get the other one first. The handler then takes another branch, and the invocation can fail on every attempt with error 570, a journal mismatch. A race between `RunAsync` futures only does not have this problem.

An awakeable and a signal are futures too.

`ctx.CallFuture` has no form with two type arguments. If the request is a string, use the typed client: `ctx.ServiceClient<IGreeterServiceClient>().GreetFuture("Alice")`.

To stop waiting after some time, add a timer and look at what came first.

```csharp fragment
var approval = ctx.Awakeable<string>();
var timeout = ctx.Timer(TimeSpan.FromDays(3));

await foreach (var (future, error) in ctx.WaitAll(approval, timeout))
{
    if (future == timeout)
        throw new TerminalException("Nobody answered in three days.", 408);

    break;
}

var answer = await approval.Value;
```

### When all futures of `Any` fail

The `AggregateException` is not a `TerminalException`. So Restate retries the handler, and `catch (TerminalException)` does not run your undo steps. To fail for good, turn it into one:

```csharp fragment
var first = ctx.CallFuture<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-a", "widget", 1));
var second = ctx.CallFuture<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-b", "widget", 1));

QuoteReply quote;
try
{
    quote = await ctx.Any(first, second);
}
catch (AggregateException error)
{
    throw new TerminalException($"No quote: {error.InnerExceptions[0].Message}", 502);
}
```

### What `RunAsync` accepts

`RunAsync` accepts less than `Run`: only code that returns a `Task` with a value, and no `RetryPolicy`. If your code returns nothing, let it return `true`.

```csharp fragment
var http = new HttpClient();

var page = ctx.RunAsync("load page", () => http.GetStringAsync("https://example.com"));
var note = ctx.RunAsync("write note", async () =>
{
    await Console.Out.WriteLineAsync("loading");
    return true;
});

await note.GetResult();
string html = await page.GetResult();
```

## Random values, time and logs

These give the same value on each attempt, or stay silent while the handler repeats finished steps.

```csharp fragment
var id = ctx.Random.NextGuid();
var number = ctx.Random.Next(1, 100);
DateTimeOffset now = await ctx.Now();

ctx.Logger.LogInformation("Working on {Id}", id);
ctx.Console.Log("working");
```

In a console project, `LogInformation` needs `using Microsoft.Extensions.Logging;`.

`ctx.Random` is for ids and keys, not for secrets. Use it outside of `Run`. Later attempts do not run the code of a finished step, so the values you take after that step would change.

## About the invocation

`ctx.InvocationId` is the id you see in the Restate UI. `ctx.Headers` holds the request headers. Names match in upper and lower case: `X-Tenant` finds `x-tenant`.

`ctx.Aborted` is cancelled when the connection of this attempt closes. Cancelling the invocation does not trigger it. Inside `Run`, use the token of the run. With a `RetryPolicy` there is no such token, so use `ctx.Aborted` there.

## JSON

Inputs, results, state and all other values are JSON. By default:

| In C# | In JSON |
|---|---|
| Property `Name` | `name`. Upper and lower case count: `Name` in the JSON is ignored |
| Property that the JSON does not have | null, 0 or `false`, also for a `string` that cannot be null |
| Enum | Its number |

An enum value keeps its number in the state and the journal. So add new members at the end, or [store the names](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/customize-properties#enums-as-strings).

To change this, call `JsonSerde.Configure` before you build the host, or on AWS Lambda in `Register`. Your editor may not suggest the method. This example ignores upper and lower case, writes enums as names, and refuses JSON without all the values of a record:

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using Restate.Sdk;
using Restate.Sdk.Hosting;

JsonSerde.Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    Converters = { new JsonStringEnumConverter() },
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
});

await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .Build()
    .RunAsync();
```

- The options hold for all services of the program. `ConfigureHttpJsonOptions` of ASP.NET Core does not change them.
- They also read what is stored already. If they cannot read a state or a result, Restate retries the handler until you correct the options. If they cannot read an input, [the invocation fails](errors.md#input-that-cannot-be-read).
- The [client](client.md#json) has its own options. Give it the same ones.
- A [native program](native-aot.md) sets them on its `JsonSerializerContext`.
