# Testing

| Package | What runs | Use it to find |
|---|---|---|
| `Restate.Sdk.Testing` | Your handler, with a mock context | Mistakes in the handler's own logic, in milliseconds |
| `Restate.Sdk.Testing.Containers` | Your service and a real Restate server in Docker | Mistakes in names, JSON, state and retries. For replay, it needs [a setting](#find-replay-mistakes) |

Use mock contexts for the branches of each handler, and a few tests with a server for the rest.

## With a mock context

The examples use xUnit v3. In an empty class library, install these packages. Without the first two, `dotnet test` runs no test and reports no error.

```bash
dotnet add package Microsoft.NET.Test.Sdk
dotnet add package xunit.runner.visualstudio
dotnet add package xunit.v3.mtp-off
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
| `SetupCall`, `SetupCallFailure`: the answer of another handler, also for a generated client | `Calls`, `Sends`, `Sleeps`, `Cancellations` |
| `SetupAwakeable`: the value of the next awakeable | |
| `SetupState` | `GetStateValue`, `HasState` |
| `SetupPromise` | `IsPromiseResolved`, `GetPromiseValue`, `GetPromiseRejection` |
| Only `MockContext`: `SetupSignal`, `SetupSignalFailure` | `AwaitedSignals`, `SignalCompletions` |
| Only `MockContext`: `CurrentTime`, the value of `ctx.Now()`. The other mocks always return 2024-01-01 | |
| Only `MockContext`: `RegisterClient`, your own typed client. The other mocks ignore it | |

Prepare a value with the type that the handler reads: `2L` for a `long`, not `2`.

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

### What a green test does not prove

A mock has no journal: it does not replay or suspend, and it does not turn values into JSON. It differs from a server in these cases:

- **Names, keys and ids** are not checked. With a wrong service name, a key for a service that has none, an empty idempotency key or an invalid awakeable id, the test passes. On a server, Restate retries the handler and the caller waits.
- **Calls, awakeables and signals** that you did not prepare return the default value, such as null or 0.
- **Promises** that you did not prepare wait, so the test hangs. Use `SetupPromise`. Or call the handler without `await`, then `ctx.ResolvePromise` on the same mock, and then await the handler. Two mocks share no promises and no state.
- **A second answer to a promise** can replace the first. A server keeps the first. `PeekPromise` returns the default value for a rejected promise, where a server throws.
- **Sleeps and timers** end at once.
- **`Race`, `Any` and `WaitAll`** on `MockContext` take the futures in the order of the arguments, not the first one that ends.
- **`Run` with a `RetryPolicy`** repeats your code without the pauses. A policy without an end runs it once.
- **State and recorded requests** are your objects, not copies. A later change to one shows in the state without `Set`, and in `Calls` and `Sends`.
- **`ctx.Random`** gives the same values in every mock.

With a mock you cannot test a rejected awakeable, a timer that ends before what it limits, request headers, the results of `Attach` and `GetOutput`, or two answers to the same call. No mock records `ResolveAwakeable`, `RejectAwakeable`, `Attach` or `Timer`. Test these with a server.

## With a real server

Add this package to [those for xUnit](#with-a-mock-context):

```bash
dotnet add package Restate.Sdk.Testing.Containers
```

`RestateTestHarness.StartAsync` starts your services on a free port, starts Restate in Docker and registers the services. `Client` then calls them. The `builder` is the one of [`RestateHost`](hosting.md#restatehost): add all your services to it. A start takes seconds, so share one harness between the tests of a class. Any test framework works. With xUnit v3:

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
    [Fact(Timeout = 30_000)]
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

Keep a time limit on each test. When a handler throws anything but a `TerminalException`, or does something that Restate refuses, Restate retries it and the client waits for ever. The time limit ends the test, but does not say why. To get the reason as the error in the test, use [the settings below](#find-replay-mistakes).

Without Docker these tests fail, they do not skip. To leave them out on such a computer, put `[Trait("Category", "Docker")]` on the test class and filter:

```shell
dotnet test --filter "Category!=Docker"
```

In xUnit v2 the methods `InitializeAsync` and `DisposeAsync` return `Task`, and there is no `TestContext`.

Disposing the harness does not wait for open invocations. It cuts them off.

`harness.Container` is the running server, a `RestateContainer`: use it for its addresses and its logs. `Client` cannot cancel an invocation, because it has no admin address. For that, create a client with the `AdminAddress` from `Container.GetAdminUri()`, as the [client page](client.md#cancel) shows.

`RestateTestHarnessOptions` has two settings:

- `Image`: the server image. The default, `RestateBuilder.RestateImage`, is the version this package was tested with, and moves with its patch releases. To keep it fixed, set `docker.restate.dev/restatedev/restate` with a full version as its tag.
- `StartupTimeout`: two minutes by default. This includes the download of the images on the first run.

If the start fails, `StartAsync` throws one of these:

| Exception | Cause |
|---|---|
| `DockerUnavailableException` | Docker does not run or cannot be reached |
| `DockerApiException` | Docker refused a request, for example because the tag of the `Image` does not exist |
| `InvalidOperationException` | Restate refused your services. The message has its answer |
| `TimeoutException` | The `StartupTimeout` has passed |

### Find replay mistakes

Restate replays a handler when it retries it, or when the handler has waited for a minute. Most tests with the harness do neither, so they pass also when the handler does something else on a replay, such as a step with a new `Guid` in its name.

To find these mistakes, start Restate with the settings below, which were tested with version 1.8. Restate then replays the handler after every wait, and does not retry it. So each mistake fails the test with its reason, for example `journal mismatch (RT0016)`. Leave out the two settings for retries in a test that needs a retry.

The harness has no such settings, so this fixture hosts the services itself. Start the project file of the tests with `<Project Sdk="Microsoft.NET.Sdk.Web">`.

```csharp
using DotNet.Testcontainers.Configurations;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Restate.Sdk;
using Restate.Sdk.Client;
using Restate.Sdk.Hosting;
using Restate.Sdk.Testing.Containers;
using Xunit;

public sealed class ReplayFixture : IAsyncLifetime
{
    private WebApplication _app = null!;
    private RestateContainer _restate = null!;

    public RestateClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenAnyIP(0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddRestate(options => options.AddService<ClockService>());
        _app = builder.Build();
        _app.MapRestate();
        await _app.StartAsync();

        // Expose the port before you build the container: it learns the address of your computer then.
        var port = (ushort)new Uri(_app.Urls.First()).Port;
        await TestcontainersSettings.ExposeHostPortsAsync(port);
        _restate = new RestateBuilder()
            .WithEnvironment("RESTATE_WORKER__INVOKER__INACTIVITY_TIMEOUT", "0s")
            .WithEnvironment("RESTATE_DEFAULT_RETRY_POLICY__MAX_ATTEMPTS", "1")
            .WithEnvironment("RESTATE_DEFAULT_RETRY_POLICY__ON_MAX_ATTEMPTS", "kill")
            .Build();
        await _restate.StartAsync();
        await _restate.RegisterDeploymentAsync(port);
        Client = _restate.CreateIngressClient();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        await _restate.DisposeAsync();
    }
}

public sealed class ClockTests(ReplayFixture fixture) : IClassFixture<ReplayFixture>
{
    [Fact(Timeout = 30_000)]
    public async Task Reads_the_year_and_waits()
    {
        var year = await fixture.Client
            .Service("ClockService")
            .Call<int>("Year", ct: TestContext.Current.CancellationToken);

        Assert.Equal(DateTime.UtcNow.Year, year);
    }
}

[Service]
public class ClockService(TimeProvider clock)
{
    [Handler]
    public async Task<int> Year(Context ctx)
    {
        var year = await ctx.Run("read year", () => clock.GetUtcNow().Year);
        await ctx.Sleep(TimeSpan.FromMilliseconds(100));
        return year;
    }
}
```

`RegisterDeploymentAsync` waits until Restate knows the services, two minutes at most. If Restate refuses them, it throws an `InvalidOperationException` with the answer.

`GetAdminUri()` and `GetIngressUri()` of the container give the addresses of the server. Its ports are free ones on your computer.

`RestateBuilder` is a [Testcontainers](https://dotnet.testcontainers.org/) builder, so the other settings of Testcontainers, such as networks, work too.

### Services with constructor parameters

The harness cannot supply constructor parameters. It starts, but a client that calls such a service waits for ever. Host the service with the fixture above, and register what it needs, as `TimeProvider` there. Without the `WithEnvironment` lines, Restate runs as in the harness.
