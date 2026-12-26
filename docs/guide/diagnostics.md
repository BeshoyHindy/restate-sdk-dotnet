# Diagnostics

The source generator in `Restate.Sdk` checks your services when you build. Each heading is the code of one message. The names in the examples are the ones to change. An error stops the build. A warning does not, unless your project has `TreatWarningsAsErrors`.

## RESTATE001

Severity: Warning

A handler has more than one input. Restate sends one value to a handler, so nothing fills the others. Unless they are optional, the build also fails, with error CS7036 in a generated file.

Wrong: `public Task<string> Greet(Context ctx, string first, string last)`. Put the values into one type.

```csharp
using Restate.Sdk;

[Service]
public class NameService
{
    [Handler]
    public Task<string> Greet(Context ctx, FullName name) => Task.FromResult($"Hello, {name.First} {name.Last}!");
}

public record FullName(string First, string Last);
```

## RESTATE002

Severity: Warning

A handler has no context. Without it the handler cannot run steps. The build also fails, with error CS1501 in a generated file.

Wrong: `public Task<string> Greet(string name)`. Add the context as the first parameter.

```csharp
using Restate.Sdk;

[Service]
public class ContextService
{
    [Handler]
    public Task<string> Greet(Context ctx, string name) => Task.FromResult($"Hello, {name}!");
}
```

## RESTATE003

Severity: Warning

A service class is inside another class. The generator skips it, so Restate never sees it. Move the class out.

## RESTATE004

Severity: Warning

A workflow has no handler named `Run`. `Run` is the main handler, which executes once per key.

Wrong: a class with `[Workflow]` that has only `[SharedHandler]` methods, or whose main handler is called `Start`. Rename it to `Run`.

```csharp
using Restate.Sdk;

[Workflow]
public class OnboardingWorkflow
{
    [Handler]
    public Task Run(WorkflowContext ctx, string userId) => Task.CompletedTask;
}
```

## RESTATE005

Severity: Error

A handler takes an `IRunContext`. Only the code inside `Run` gets one.

Wrong: `public Task<string> Load(IRunContext run)`. Take a `Context`, and use the `IRunContext` that `Run` gives you.

```csharp
using Restate.Sdk;

[Service]
public class PageService
{
    private static readonly HttpClient Http = new();

    [Handler]
    public async Task<string> Load(Context ctx, string url)
    {
        return await ctx.Run("load page", run => Http.GetStringAsync(url, run.CancellationToken));
    }
}
```

## RESTATE007

Severity: Warning

A `[Service]` has a `[SharedHandler]`. The handlers of a service always run side by side, so the word "shared" has no effect. Use `[Handler]`.

## RESTATE008

Severity: Warning

A service class is not `public`, or it is `abstract`. The generator skips it, so Restate never sees it. Make it `public` and not `abstract`.

## RESTATE009

Severity: Error

An attribute holds a duration that is negative, or is not a `TimeSpan` in text form.

Wrong: `[Handler(InactivityTimeout = "5 minutes")]`. Write hours, minutes and seconds, with days and a point in front if you need them: `"7.00:00:00"`. Write parts of a second with a point: `"00:00:01.5"`.

```csharp
using Restate.Sdk;

[Service]
public class SlowService
{
    [Handler(InactivityTimeout = "00:05:00")]
    public Task Work(Context ctx) => Task.CompletedTask;
}
```

## RESTATE010

Severity: Error

A handler is `async void`. Restate cannot wait for it: it records success at once, and an exception in the handler ends your program.

Wrong: `public async void Notify(Context ctx)`. Return a `Task`.

```csharp
using Restate.Sdk;

[Service]
public class NotifyService
{
    [Handler]
    public async Task Notify(Context ctx) => await ctx.Run("notify", () => Console.Out.WriteLineAsync("done"));
}
```

## RESTATE011

Severity: Error

A handler takes a context that Restate does not give to it, so every attempt would fail. The kind of the service and the attribute of the handler decide:

| | `[Handler]` | `[SharedHandler]` |
|---|---|---|
| `[Service]` | `Context` | `Context` |
| `[VirtualObject]` | `ObjectContext` | `SharedObjectContext` |
| `[Workflow]` | `WorkflowContext` | `SharedWorkflowContext` |

A base class of that context works too, and so does an [interface](service-types.md#share-code-between-handlers) that it has.

Wrong: `public Task<int> Get(ObjectContext ctx)` with `[SharedHandler]`. Such a handler can only read the state, so take a `SharedObjectContext`.

```csharp
using Restate.Sdk;

[VirtualObject]
public class StockObject
{
    private static readonly StateKey<int> Stock = new("stock");

    [SharedHandler]
    public async Task<int> Get(SharedObjectContext ctx) => await ctx.Get(Stock);
}
```

## RESTATE012

Severity: Error

Restate refuses the name of a service or a handler, so it would not register any service of your program. A name starts with a letter, and has only these characters:

- a service: `A` to `Z`, `a` to `z`, digits, `.`, `_` and `-`
- a handler: `A` to `Z`, `a` to `z`, digits and `_`

A name can also start with `_` and a letter or digit. A service cannot have the name `openapi` or one that starts with `restate`, in upper or lower case.

Wrong: `[Handler(Name = "create-order")]`, or a class `RestateGreeter`. Set another `Name`.

```csharp
using Restate.Sdk;

[Service(Name = "orders.v1")]
public class RestateOrders
{
    [Handler(Name = "create_order")]
    public Task CreateOrder(Context ctx) => Task.CompletedTask;
}
```

## RESTATE013

Severity: Warning

A method has `[Handler]` or `[SharedHandler]`, but it is not `public`, or it is in a base class of the service. The generator skips it, so a call to it gets error 404.

Wrong: `[Handler] Task Health(Context ctx)`, which is private because C# methods are private by default. Make it `public`. For a method of a base class, add a handler with the same method name to the service that overrides or calls it. The warning stays while the service has no method of that name with `[Handler]` or `[SharedHandler]`. A base class that is a service itself gives no warning.

```csharp
using Restate.Sdk;

public abstract class HealthBase
{
    public virtual Task<string> Health(Context ctx) => Task.FromResult("ok");
}

[Service]
public class PaymentService : HealthBase
{
    [Handler]
    public override Task<string> Health(Context ctx) => base.Health(ctx);
}
```

## RESTATE014

Severity: Warning

A duration is in days, although it looks like hours or seconds. .NET reads a first number above 23 as days, and a number alone too: `"24:00:00"` is 24 days, and `"30"` is 30 days.

Write days with a point: `"1.00:00:00"` is one day, which is 24 hours. Write seconds as `"00:00:30"`. A number alone gives no warning for a retention, because days are common there.

```csharp
using Restate.Sdk;

[Service]
public class ReportService
{
    [Handler(JournalRetention = "2.00:00:00")]
    public Task Create(Context ctx) => Task.CompletedTask;
}
```

## RESTATE015

Severity: Warning

A workflow has a second `[Handler]`, or its `Run` is a `[SharedHandler]`. Restate runs one `[Handler]` per key, so a second one gets error 409 after `Run`. A shared `Run` can run more than once per key.

Use `[Handler]` for `Run`, and `[SharedHandler]` with a `SharedWorkflowContext` for every other handler.

```csharp
using Restate.Sdk;

[Workflow]
public class DeliveryWorkflow
{
    [Handler]
    public Task Run(WorkflowContext ctx) => ctx.Promise<bool>("arrived").AsTask();

    [SharedHandler]
    public Task Arrive(SharedWorkflowContext ctx)
    {
        ctx.ResolvePromise("arrived", true);
        return Task.CompletedTask;
    }
}
```
