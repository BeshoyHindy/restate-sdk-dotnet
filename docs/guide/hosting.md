# Hosting

Restate connects to your service over HTTP. Your program has to serve two routes, `/discover` and `/invoke/{service}/{handler}`. There are two ways to do that.

| Use | When |
|---|---|
| `RestateHost` | The program does nothing but run handlers, and their classes take no constructor parameters |
| `AddRestate` and `MapRestate` | The program is an ASP.NET Core app, or your classes need other services |

For AWS Lambda see [AWS Lambda](lambda.md), for a native program see [Native AOT](native-aot.md).

## RestateHost

```csharp
using Restate.Sdk.Hosting;

await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .AddVirtualObject<CounterObject>()
    .AddWorkflow<SignupWorkflow>()
    .WithPort(9080)
    .Build()
    .RunAsync();
```

The port is 9080 if you do not set it. `WithPort(0)` takes a free port, for example in a test. After `StartAsync` on the built app, its `Urls` show which one.

`RestateHost` listens on every network address of the computer, and `ASPNETCORE_URLS` does not change that. So others in your network can [run your handlers](request-identity.md#what-a-caller-can-do-without-keys). Set identity keys, or close the port in the firewall. To choose the address yourself, use ASP.NET Core as below.

## ASP.NET Core

```csharp
using Restate.Sdk;
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<IPriceList, PriceList>();
builder.Services.AddRestate(options => options.AddService<ShopService>());

var app = builder.Build();
app.MapRestate();
await app.RunAsync();

[Service]
public class ShopService(IPriceList prices)
{
    [Handler]
    public async Task<decimal> GetPrice(Context ctx, string sku)
    {
        return await ctx.Run("read price", () => prices.Find(sku));
    }
}

public interface IPriceList
{
    decimal Find(string sku);
}

public class PriceList : IPriceList
{
    public decimal Find(string sku) => 9.99m;
}
```

Add the other types with `options.AddVirtualObject<T>()` and `options.AddWorkflow<T>()`.

`AddRestate` registers your classes as scoped services, and each attempt gets its own scope.

You can call `AddRestate` more than once, for example in the app and in a library. The app serves the services of all calls. A class with the service name of an earlier one replaces it, for example in a test. If several calls set identity keys, only the last ones count.

### Register the app with Restate

Restate uses HTTP/2, but ASP.NET Core answers HTTP/1.1 on a port without TLS. So tell Restate to use HTTP/1.1 for this address. Start the app on all addresses, so that the Restate container can reach it, and register it.

```bash background
dotnet run --urls http://0.0.0.0:9080
```

```bash
curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9080", "use_http_11": true}'
```

If nothing else uses the port, you can switch it to HTTP/2 instead, as `RestateHost` does, and register without `use_http_11`. Browsers and most other clients then cannot use the port.

```csharp
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.ConfigureEndpointDefaults(listen => listen.Protocols = HttpProtocols.Http2);

    // Without a ping, a handler that waits on a lost connection stays in memory.
    kestrel.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
});
builder.Services.AddRestate(options => options.AddService<GreeterService>());

var app = builder.Build();
app.MapRestate();
await app.RunAsync();
```

### Under a path

`app.MapGroup("/restate").MapRestate()` serves the routes under `/restate`. Register the address with the same path: `http://host.docker.internal:9080/restate`.

### Limits of Kestrel

A handler can wait for minutes, and a journal can be large. So `MapRestate` turns off two limits of Kestrel for invocations: the minimum data rate and the maximum body size. Your other routes keep both.

If your app has a default request timeout (`DefaultPolicy` of `AddRequestTimeouts`), it does not end invocations. A timeout that you set for the group of `MapRestate` does.

`MapRestate` also turns on TCP keep-alive for the connections of Restate, unless your app already did. If the network drops an idle connection silently, the handlers that wait on it end after about a minute, on systems that accept these settings.

So without identity keys, one caller can keep requests open and use up the memory of the app. If others than Restate can reach the app, set up [Request identity](request-identity.md). Then the SDK refuses their requests before it turns off the limits.

## Before you deploy

- Let only your Restate server call the service: see [Request identity](request-identity.md).
- Give each version its own address: see [Versioning](https://docs.restate.dev/services/versioning) in the Restate documentation.

## When the app stops

Handlers that wait for Restate suspend at once, and Restate continues them on another instance, or on this one after a restart. A step that is executing ends first, and its result is stored.

The app waits for such a step, and for a handler that waits for anything else, at most as long as `HostOptions.ShutdownTimeout` allows. The default is 30 seconds. After that the request is cut off, and Restate runs the step again. So set a timeout that is longer than your longest step.

If your app goes on serving requests for a while after it was told to stop, each attempt ends at its first wait. Handlers still make progress, but with one attempt for each wait. AWS Lambda has no such stop.

## Message size

The SDK rejects a single message over 128 MiB, for example one large value in the state. The Restate server has a lower limit by default, set by `message-size-limit`. You meet the limit of the SDK only if you raise that one.
