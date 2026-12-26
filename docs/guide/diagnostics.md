# Diagnostics

The source generator in `Restate.Sdk` checks your services when you build. Each heading is the code of one message. The names in the examples are the ones to change.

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
