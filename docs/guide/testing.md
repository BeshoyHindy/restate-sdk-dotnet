# Testing

| Package | What runs | Use it to find |
|---|---|---|
| `Restate.Sdk.Testing` | Your handler, with a mock context | Mistakes in the handler's own logic, in milliseconds |
| `Restate.Sdk.Testing.Containers` | Your service and a real Restate server in Docker | Mistakes in names, JSON, state, retries and replay |

Use mock contexts for the branches of each handler, and a few tests with a server for the rest. A mock context has no journal: it does not retry, replay or suspend, and it does not turn values into JSON. So a mock differs from a server in these cases:

- A sleep or a timer ends at once.
- A call that you did not prepare returns the default value, such as null or 0.
- With `MockContext`, `Race` returns its first argument, not the first one that ends.
- State returns the object that you stored. A change to it shows without `Set`.

## With a mock context

```bash
dotnet add package Restate.Sdk.Testing
```

Create the context, call the handler like any method, and check the result.

```csharp
using Restate.Sdk;
using Restate.Sdk.Testing;
using Xunit;

public class WelcomeTests
{
    [Fact]
    public async Task Greets_and_sends_an_email()
    {
        var ctx = new MockContext();
        ctx.SetupCall("GreeterService", "Greet", "Hello, Alice!");

        var greeting = await new WelcomeService().Welcome(ctx, "Alice");

        Assert.Equal("Hello, Alice!", greeting);
        Assert.Equal("EmailService", Assert.Single(ctx.Sends).Service);
    }

    [Fact]
    public async Task Passes_a_failure_on()
    {
        var ctx = new MockContext();
        ctx.SetupCallFailure("GreeterService", "Greet", new TerminalException("closed", 503));

        await Assert.ThrowsAsync<TerminalException>(() => new WelcomeService().Welcome(ctx, "Alice"));
    }
}

[Service]
public class WelcomeService
{
    [Handler]
    public async Task<string> Welcome(Context ctx, string name)
    {
        var greeting = await ctx.Call<string, string>("GreeterService", "Greet", name);
        await ctx.Send("EmailService", "SendEmail", new EmailRequest("alice@example.com", "Welcome", greeting));
        return greeting;
    }
}

public record EmailRequest(string To, string Subject, string Body);
```

There is one mock for each context.

| Handler takes | Mock |
|---|---|
| `Context` | `MockContext` |
| `ObjectContext` | `MockObjectContext` |
| `SharedObjectContext` | `MockSharedObjectContext` |
| `WorkflowContext` | `MockWorkflowContext` |
| `SharedWorkflowContext` | `MockSharedWorkflowContext` |

| Prepare | Check |
|---|---|
| `SetupCall`, `SetupCallFailure`: the answer of another handler | `Calls`, `Sends`, `Sleeps`, `Cancellations` |
| `SetupAwakeable`: the value of the next awakeable | |
| `SetupState` | `GetStateValue`, `HasState` |
| `SetupPromise` | `IsPromiseResolved`, `GetPromiseValue`, `GetPromiseRejection` |
| `RegisterClient`: your own typed client | |

`MockContext` also has `SetupSignal`, `SetupSignalFailure` and `CurrentTime`, the value of `ctx.Now()`. A `Run` whose `RetryPolicy` has an end repeats your code without the pauses, and then throws the same `TerminalException` as on a server. Without an end, it runs your code once.

Each entry of `Calls` and `Sends` has the `Service`, `Key`, `Handler`, `Request`, `IdempotencyKey`, `Scope` and `LimitKey`. A send also has the `Delay`.

```csharp
using Restate.Sdk;
using Restate.Sdk.Testing;
using Xunit;

public class TallyTests
{
    [Fact]
    public async Task Adds_to_the_stored_value()
    {
        var ctx = new MockObjectContext("my-tally");
        ctx.SetupState("count", 2);

        Assert.Equal(5, await new Tally().Add(ctx, 3));
        Assert.Equal(5, ctx.GetStateValue<int>("count"));
    }
}

[VirtualObject]
public class Tally
{
    private static readonly StateKey<int> Count = new("count");

    [Handler]
    public async Task<int> Add(ObjectContext ctx, int delta)
    {
        var next = await ctx.Get(Count) + delta;
        ctx.Set(Count, next);
        return next;
    }
}
```

## With a real server

```bash
dotnet add package Restate.Sdk.Testing.Containers
```

`RestateTestHarness.StartAsync` starts your services on a free port, starts Restate in Docker and registers the services. `Client` then calls them. The `builder` is the one of [`RestateHost`](hosting.md#restatehost): add all your services to it. A start takes seconds, so share one harness between the tests of a class. Any test framework works. With xUnit v3, from the package `xunit.v3.mtp-off`, which runs with `dotnet test`:

```csharp
using Restate.Sdk;
using Restate.Sdk.Testing.Containers;
using Xunit;

public sealed class RestateFixture : IAsyncLifetime
{
    public RestateTestHarness Restate { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Restate = await RestateTestHarness.StartAsync(builder => builder.AddService<GreeterService>());
    }

    public ValueTask DisposeAsync()
    {
        return Restate.DisposeAsync();
    }
}

public sealed class GreeterTests(RestateFixture fixture) : IClassFixture<RestateFixture>
{
    [Fact]
    public async Task Greets()
    {
        var greeting = await fixture.Restate.Client
            .Service("GreeterService")
            .Call<string>("Greet", "World", TestContext.Current.CancellationToken);

        Assert.Equal("Hello, World!", greeting);
    }
}

[Service]
public class GreeterService
{
    [Handler]
    public Task<string> Greet(Context ctx, string name) => Task.FromResult($"Hello, {name}!");
}
```

Without Docker these tests fail, they do not skip. To leave them out on such a computer, put `[Trait("Category", "Docker")]` on the test class and filter:

```shell
dotnet test --filter "Category!=Docker"
```

In xUnit v2 the methods `InitializeAsync` and `DisposeAsync` return `Task`, and there is no `TestContext`.

Disposing the harness does not wait for open invocations. It cuts them off.

`harness.Container` is the running server, a `RestateContainer`: use it for its addresses and its logs. `Client` cannot cancel an invocation, because it has no admin address. For that, create a client with the `AdminAddress` from `Container.GetAdminUri()`, as the [client page](client.md#cancel) shows.

`RestateTestHarnessOptions` has two settings:

- `Image`: the server image. The default, `RestateBuilder.RestateImage`, is the version this package was tested with, and moves with its patch releases. To keep it fixed, set `docker.restate.dev/restatedev/restate` with a full version as its tag.
- `StartupTimeout`: two minutes by default.

If the start fails, `StartAsync` throws one of these:

| Exception | Cause |
|---|---|
| `DockerUnavailableException` | Docker does not run or cannot be reached |
| `InvalidOperationException` | Restate refused your services. The message has its answer |
| `TimeoutException` | The `StartupTimeout` has passed |

### Services with constructor parameters

The harness cannot supply constructor parameters. Host the services yourself, and register them with a `RestateContainer`. Expose the port before you build the container, because the container learns the address of your computer when it is built.

The example is a program in a web project. For the same code in a test, start the project file of the tests with `<Project Sdk="Microsoft.NET.Sdk.Web">`.

```csharp
using DotNet.Testcontainers.Configurations;
using Restate.Sdk;
using Restate.Sdk.Hosting;
using Restate.Sdk.Testing.Containers;

const ushort port = 9080;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel =>
    kestrel.ListenAnyIP(port, listen => listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddRestate(options => options.AddService<ClockService>());

await using var app = builder.Build();
app.MapRestate();
await app.StartAsync();

await TestcontainersSettings.ExposeHostPortsAsync(port);
await using var restate = new RestateBuilder().Build();
await restate.StartAsync();
await restate.RegisterDeploymentAsync(port);

using var client = restate.CreateIngressClient();
Console.WriteLine(await client.Service("ClockService").Call<int>("Year"));

[Service]
public class ClockService(TimeProvider clock)
{
    [Handler]
    public async Task<int> Year(Context ctx)
    {
        return await ctx.Run("read year", () => clock.GetUtcNow().Year);
    }
}
```

`RegisterDeploymentAsync` waits until Restate knows the services, two minutes at most. If Restate refuses them, it throws an `InvalidOperationException` with the answer.

`restate.GetAdminUri()` and `restate.GetIngressUri()` give the addresses of the server. Its ports are free ones on your computer.

`RestateBuilder` is a [Testcontainers](https://dotnet.testcontainers.org/) builder, so the other settings of Testcontainers, such as networks, work too.
