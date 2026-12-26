# Service types

| Type | State | How many handlers run at once | Use it for |
|---|---|---|---|
| Service | None | Any number | Work that stands alone: send an email, book a trip |
| Virtual object | Kept per key | One `[Handler]` per key, any number of `[SharedHandler]` | A thing with an identity: a cart, an account, a counter |
| Workflow | Kept per key | `Run` once per key, any number of `[SharedHandler]` | A process with a beginning and an end: a signup, an order |

A service is a public C# class. The source generator does not support records, F# or Visual Basic.

A handler is a public method of that class with `[Handler]` or `[SharedHandler]`. A method of a base class [does not count](diagnostics.md#restate013). A handler takes the context of its type, and at most one input.

Restate knows a service by its class name and a handler by its method name. Set `Name` on the attribute to use another name. Restate [refuses some names](diagnostics.md#restate012), such as one with a hyphen for a handler.

## Service

```csharp
using Restate.Sdk;

[Service]
public class EmailService(IEmailSender sender)
{
    [Handler]
    public async Task SendEmail(Context ctx, EmailRequest request)
    {
        await ctx.Run("send email", () => sender.SendAsync(request.To, request.Subject, request.Body));
    }
}

public record EmailRequest(string To, string Subject, string Body);

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string body);
}
```

A class with constructor parameters needs a host that can supply them: see [Hosting](hosting.md).

## Virtual object

Each key has its own state. For one key, Restate runs one `[Handler]` at a time and lets the others wait, so you need no lock. A `[SharedHandler]` can run beside it and can only read the state.

```csharp
using Restate.Sdk;

[VirtualObject]
public class Counter
{
    private static readonly StateKey<int> Count = new("count");

    [Handler]
    public async Task<int> Add(ObjectContext ctx, int delta)
    {
        var next = await ctx.Get(Count) + delta;
        ctx.Set(Count, next);
        return next;
    }

    [Handler]
    public Task Reset(ObjectContext ctx)
    {
        ctx.ClearAll();
        return Task.CompletedTask;
    }

    [SharedHandler]
    public async Task<int> Get(SharedObjectContext ctx)
    {
        return await ctx.Get(Count);
    }
}
```

`ctx.Key` is the key of the invocation.

## Workflow

`Run` executes once per key. The other handlers read the state or resolve a promise that `Run` waits for.

```csharp
using Restate.Sdk;

[Workflow]
public class SignupWorkflow
{
    private static readonly StateKey<string> Status = new("status");

    [Handler]
    public async Task<bool> Run(WorkflowContext ctx, SignupRequest request)
    {
        ctx.Set(Status, "awaiting-verification");

        var key = ctx.Key;
        await ctx.Run("send link", () => Console.Out.WriteLineAsync($"To {request.Email}: confirm signup {key}"));

        // The handler can wait for days. Restate runs it again when the promise is resolved.
        await ctx.Promise<bool>("verified");

        ctx.Set(Status, "completed");
        return true;
    }

    [SharedHandler]
    public Task Verify(SharedWorkflowContext ctx)
    {
        ctx.ResolvePromise("verified", true);
        return Task.CompletedTask;
    }

    [SharedHandler]
    public async Task<string> GetStatus(SharedWorkflowContext ctx)
    {
        return await ctx.Get(Status) ?? "unknown";
    }
}

public record SignupRequest(string Email, string Name);
```

## Input that can be left out

A caller can leave out the body when the parameter is nullable or has a default value.

```csharp
using Restate.Sdk;

[Service]
public class SearchService
{
    [Handler]
    public Task<string> Find(Context ctx, string? text) => Task.FromResult(text ?? "everything");

    [Handler]
    public Task<string> Latest(Context ctx, int count = 10) => Task.FromResult($"{count} newest");
}
```

Without a body, or with JSON `null`, `Find` gets null and `Latest` gets 10. A default value does not count when the class has another method with the same name. Restate learns this when you register the service. So register it again after you make an input optional, and once after you update from version 0.6.2 or older. Any other handler needs a value: see [Input that cannot be read](errors.md#input-that-cannot-be-read).

## Results and inputs with derived types

Mark the base type with `[JsonDerivedType]`, and declare it as the input or the result. The JSON of the result then has a `$type`, which tells the reader the derived type. A handler needs the `$type` in its input too.

```csharp
using System.Text.Json.Serialization;
using Restate.Sdk;

[Service]
public class ShapeService
{
    [Handler]
    public Task<Shape> Grow(Context ctx, Shape shape) => Task.FromResult<Shape>(shape switch
    {
        Circle circle => circle with { Radius = circle.Radius * 2 },
        _ => shape
    });
}

[JsonDerivedType(typeof(Circle), "circle")]
[JsonDerivedType(typeof(Square), "square")]
public abstract record Shape;

public record Circle(double Radius) : Shape;

public record Square(double Side) : Shape;
```

A typed client and a call with an `object` write the value as its own type, without `$type`, because other handlers take the derived type and some of them refuse a member they do not know. To send a derived value to a handler that takes the base type, name the base type: `ctx.Call<Shape, Shape>("ShapeService", "Grow", circle)` or `ctx.Send<Shape>("ShapeService", "Grow", circle)`.

## Share code between handlers

A helper method can take an interface in place of a context class. It then works in every handler whose context has that interface.

```csharp
using Restate.Sdk;

public static class Steps
{
    public static async ValueTask<string> NewOrderNumber(this IContext ctx)
    {
        return await ctx.Run("create order number", () => $"order-{Guid.NewGuid():N}");
    }

    public static async ValueTask<int> Increase(this IObjectContext ctx, StateKey<int> counter)
    {
        var next = await ctx.Get(counter) + 1;
        ctx.Set(counter, next);
        return next;
    }
}
```

| Interface | Adds | Works in |
|---|---|---|
| `IContext` | Steps, calls, sends, waits | Every handler |
| `ISharedObjectContext` | The key, reading state | Virtual objects and workflows |
| `IObjectContext` | Writing state | `[Handler]` of a virtual object, `Run` of a workflow |
| `ISharedWorkflowContext` | Reading, resolving and rejecting promises | Workflows |
| `IWorkflowContext` | Waiting for a promise | `Run` of a workflow |

The interfaces have no typed clients, combinators, `Random` or `Console`. A helper that needs one of these takes `Context`, the base class of every context.

## Options of a handler

`[Handler]` and `[SharedHandler]` take these options. A duration is a `TimeSpan` in text form: `"00:05:00"` is five minutes, `"7.00:00:00"` is seven days. Write 24 hours as `"1.00:00:00"`, because `"24:00:00"` [is 24 days](diagnostics.md#restate014).

| Option | Meaning |
|---|---|
| `Name` | The handler name that callers use |
| `InactivityTimeout` | How long a handler can be silent before Restate asks it to suspend |
| `AbortTimeout` | How long Restate then waits before it closes the connection |
| `IdempotencyRetention` | How long the answer to an idempotency key is kept |
| `JournalRetention` | How long the steps of a finished invocation are kept |
| `IngressPrivate` | `true`: only other handlers can call it |

A workflow has one more: `[Workflow(WorkflowRetention = "7.00:00:00")]`. It says how long Restate keeps the state, the promises and the result after `Run` has ended. The default is one day.
