# Scope and limit key

A **scope** is a named group of invocations. A rule on the Restate server limits how many of them run
at the same time, so a slow dependency behind one scope cannot drain the capacity every other handler
shares. **Without a rule, nothing is limited**: see [Set the limit](#set-the-limit).

A **limit key** narrows that limit further, to the invocations inside the scope that share the same
key — one tenant, one customer, one device. The scope caps the total; the limit key caps each
tenant's share of it.

Both are optional. Set them for each call or send with `CallOptions` and `SendOptions`.

The services and types in the examples are on [this page](example-services.md).

**The same key in another scope is another object.** A virtual object `Counter` with the key `k1` has one
state without a scope and another state in the scope `pricing`. The same is true for a workflow. An
idempotency key also counts only inside its scope. If you add a scope to the calls of an object that has
state, they reach a new, empty object.

## Set the limit

Give the scope a rule with the `restate` command, which is also in the Docker image of the server. With
the container from the README:

```bash
docker exec restate restate --yes rules set "pricing" --concurrency 50
docker exec restate restate --yes rules set "pricing/*" --concurrency 5
```

The first rule lets 50 invocations run in the scope `pricing`. The second one lets 5 run for each limit
key in it. The [Restate documentation](https://docs.restate.dev/services/flow-control) describes the
other patterns, and how to list, disable and delete rules.

## Setting them on a call or a send

`CallOptions.WithScope` and `SendOptions.WithScope` each have a one-argument form for a scope and a
two-argument form for a scope plus a limit key:

```csharp fragment
var request = new QuoteRequest("tenant-a", "widget", 2);

// A call in a scope
var quote = await ctx.Call<QuoteReply>("PricingService", "Quote", request,
    CallOptions.WithScope("pricing"));

// A call in a scope, narrowed to one tenant
var tenantQuote = await ctx.Call<QuoteReply>("PricingService", "Quote", request,
    CallOptions.WithScope("pricing", "tenant-a"));

// A non-blocking call future takes the same options
var pending = ctx.CallFuture<QuoteReply>("PricingService", "Quote", request,
    CallOptions.WithScope("pricing"));

// A one-way send
await ctx.Send("PricingService", "Quote", request, SendOptions.WithScope("pricing"));
```

To combine the scope with other options, use an object initializer:

```csharp fragment
var request = new QuoteRequest("tenant-a", "widget", 2);

var quote = await ctx.Call<QuoteReply>("PricingService", "Quote", request,
    new CallOptions { Scope = "pricing", LimitKey = "tenant-a", IdempotencyKey = "order-123" });

await ctx.Send("PricingService", "Quote", request,
    new SendOptions { Scope = "pricing", Delay = TimeSpan.FromHours(1) });
```

## Typed clients

The generated typed clients take the same options. A call client takes `CallOptions` per method:

```csharp fragment
var request = new QuoteRequest("tenant-a", "widget", 2);

var pricing = ctx.ServiceClient<IPricingServiceClient>();
var quote = await pricing.QuoteAsync(request, CallOptions.WithScope("pricing", "tenant-a"));
var pending = pricing.QuoteFuture(request, CallOptions.WithScope("pricing"));
```

A send client takes `SendOptions` once, when the client is created, and every send it makes carries
them:

```csharp fragment
var email = ctx.ServiceSendClient<IEmailServiceSendClient>(SendOptions.WithScope("notifications"));
await email.SendEmailSend(new EmailRequest("alice@example.com", "Welcome", "Hello, Alice!"));
```

## From another program

The [client](client.md) accepts the same `CallOptions` and `SendOptions`:

```csharp fragment
var quote = await client.Service("PricingService")
    .Call<QuoteReply>("Quote", new QuoteRequest("tenant-a", "widget", 2), CallOptions.WithScope("pricing", "tenant-a"));

await client.Service("EmailService")
    .Send("SendEmail", new EmailRequest("alice@example.com", "Welcome", "Hello, Alice!"), SendOptions.WithScope("notifications"));
```

`WithScope` returns a client that uses the scope for every call, send and lookup. A scope in the
options still wins, and a limit key needs no scope beside it:

```csharp fragment
var pricing = client.WithScope("pricing");
var request = new QuoteRequest("tenant-a", "widget", 2);

// Runs in "pricing"
var quote = await pricing.Service("PricingService").Call<QuoteReply>("Quote", request);

// Runs in "pricing", narrowed to one tenant
var limited = await pricing.Service("PricingService").Call<QuoteReply>("Quote", request,
    new CallOptions { LimitKey = "tenant-a" });

// Runs in "promotions"
var promotion = await pricing.Service("PricingService").Call<QuoteReply>("Quote", request,
    CallOptions.WithScope("promotions"));
```

The new client shares the `HttpClient` and the options of the first one, so `Cancel` works too. Disposing it leaves the first one usable.

A lookup finds only invocations of its own scope, because the invocation id depends on the scope.
Pass the scope, or use the client that has it:

```csharp fragment
var signup = await client.LookupWorkflow("SignupWorkflow", "alice", "signups");
var same = await client.WithScope("signups").LookupWorkflow("SignupWorkflow", "alice");
```

## A limit key needs a scope

The server ignores a limit key without a scope. So the SDK throws an `ArgumentException` before it
sends anything:

```text
A limit key requires a scope; set Scope alongside LimitKey.
```

## Allowed values

- A **scope** has 1 to 36 characters: letters from `a` to `z` and `A` to `Z`, digits, `_`, `.` and `-`.
- A **limit key** has one or two parts like that, with a `/` between them, such as `tenant-a/user-42`.

An email address does not fit, and neither does a GUID with a prefix, because a GUID alone has 36
characters. The client gets status 400 for a value that does not fit. In a handler, the attempt fails
and Restate retries it until you correct the code.

## Which server you need

In a handler, both options need service protocol V7. Restate 1.8 uses it by default, 1.7 only if the
operator switches it on. If the server chose an older version, the SDK throws an
`ArgumentException`, because the server would ignore the options:

```text
A scope or limit key requires service protocol V7, but the negotiated version is V6. The server must negotiate protocol V7 for this call (restate-server 1.8 does by default).
```

The client needs Restate 1.8, or 1.7 with the setting `RESTATE_EXPERIMENTAL_ENABLE_VQUEUES=true`.
Without the setting, 1.7 answers with status 400:

```text
scoped invocations require vqueues to be enabled
```

Use 1.7.3 or later with this setting. Before that, a send with a delay of more than about two years
stops the server.

## Do not change the scope of a running invocation

Restate compares the scope and the limit key when it runs a handler again. A different value fails
the attempt, and Restate retries it. So take the scope from the request, the state or a step, and
not from configuration that can change.

## In a test

The mock contexts check the rule for the limit key too, and record both values:

```csharp
using Restate.Sdk;
using Restate.Sdk.Testing;
using Xunit;

public class ScopeTests
{
    [Fact]
    public async Task Call_carries_the_scope()
    {
        var ctx = new MockContext();
        ctx.SetupCall("PricingService", "Quote", new QuoteReply("widget", 2, 500));

        await ctx.Call<QuoteReply>("PricingService", "Quote", new QuoteRequest("tenant-a", "widget", 2),
            CallOptions.WithScope("pricing", "tenant-a"));

        Assert.Equal("pricing", ctx.Calls[0].Scope);
        Assert.Equal("tenant-a", ctx.Calls[0].LimitKey);
    }
}
```

A mock context does not check the protocol version. See [Testing](testing.md).

The [ScopedClient sample](https://github.com/BeshoyHindy/restate-sdk-dotnet/tree/main/samples/ScopedClient)
is a complete program that uses both sides.
