# Hosting

Restate connects to your service over HTTP. Your program has to serve two routes, `/discover` and `/invoke/{service}/{handler}`. There are two ways to do that.

| Use | When |
|---|---|
| `RestateHost` | The program does nothing but run handlers, and their classes take no constructor parameters |
| `AddRestate` and `MapRestate` | The program is an ASP.NET Core app, or your classes need other services |

For AWS Lambda see [AWS Lambda](lambda.md), for a native program see [Native AOT](native-aot.md).

## RestateHost

A console project is enough, as in the [README](https://github.com/BeshoyHindy/restate-sdk-dotnet#run-your-first-service). The classes are on [this page](example-services.md).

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

`RestateHost` reads `appsettings.json` and environment variables, for example for log levels. `dotnet publish` does not copy the file from a console project. For that, add this to the project file:

```xml
<ItemGroup>
  <Content Include="appsettings.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## ASP.NET Core

Create a web project. In a console project, `WebApplication` does not compile.

```bash
dotnet new web -n Shop
cd Shop
dotnet add package Restate.Sdk
```

Replace the content of `Program.cs`.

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

### Access rules and ports

To set an access rule or a port for the routes, put them in a group.

If your app asks for a login on every route (`FallbackPolicy`), Restate gets 401 too. Let its routes through with `app.MapGroup("").AllowAnonymous().MapRestate()`. Then everyone who reaches the app can call them, so set up [Request identity](request-identity.md).

If your app listens on two ports, `app.MapGroup("").RequireHost("*:9080").MapRestate()` serves the routes only on port 9080. Register the address with that port. This is no protection. It compares the port in the `Host` header, and a caller can write any port there. Set identity keys as well.

### Behind a proxy

Restate keeps a request open while the handler runs. Many proxies collect the whole request before they pass it on. Then you can register the app, but handlers start after a minute or not at all.

For nginx, turn that off:

```text
location / {
    proxy_pass http://127.0.0.1:9080;
    proxy_http_version 1.1;
    proxy_request_buffering off;
    proxy_buffering off;

    # A request holds the results of all earlier steps. The default limit is 1 MB.
    client_max_body_size 0;

    # Longer than your longest step and your inactivity timeout.
    proxy_read_timeout 1h;
    client_body_timeout 1h;
}
```

YARP has no such setting. Let Restate call your app directly if you can. If not, set the inactivity timeout of every handler to zero:

```csharp
using Restate.Sdk;

[Service]
public class OrderService
{
    [Handler(InactivityTimeout = "00:00:00")]
    public async Task<string> Place(Context ctx, string sku)
    {
        return await ctx.Run("place order", () => $"order for {sku}");
    }
}
```

Restate then ends its request at once, and the proxy passes it on. This has a price:

- Each wait ends the attempt, and Restate starts a new one afterwards. For what that means for a `RunAsync` that still runs, see [Futures](durable-building-blocks.md#futures).
- A step must end within the [`AbortTimeout`](service-types.md#options-of-a-handler) of the handler.
- YARP cuts off a request after 100 seconds without data. If a step takes longer, raise `ActivityTimeout` in the `HttpRequest` settings of the cluster.

### Limits of Kestrel

A handler can wait for minutes, and a journal can be large. So `MapRestate` turns off two limits of Kestrel for invocations: the minimum data rate and the maximum body size. Your other routes keep both.

If your app has a default request timeout (`DefaultPolicy` of `AddRequestTimeouts`), it does not end invocations. A timeout that you set for the group of `MapRestate` does.

`MapRestate` also turns on TCP keep-alive for the connections of Restate, unless your app already did. If the network drops an idle connection silently, the handlers that wait on it end after about a minute, on systems that accept these settings.

So without identity keys, one caller can keep requests open and use up the memory of the app. If others than Restate can reach the app, set up [Request identity](request-identity.md). Then the SDK refuses their requests before it turns off the limits.

## Health probe

The SDK has no route for a health probe. Add one to your app, for example `app.MapGet("/health", () => "ok")`.

A `RestateHost` answers only HTTP/2, and so does an app that you switched to it. An HTTP probe of Kubernetes uses HTTP/1.1 and gets 400. Use a `tcpSocket` probe there.

Do not probe `/discover`: with identity keys it answers 401.

## In a container

Both hosts need the ASP.NET Core runtime, also in a console project. So build on the image `aspnet`. On `mcr.microsoft.com/dotnet/runtime` the program does not start. This `Dockerfile` is for a project with the name `Greeter`:

```text
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish Greeter.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "Greeter.dll"]
```

Put `bin` and `obj` into a file `.dockerignore`, so that the build in the container does not use those of your computer. If your project targets .NET 11, write `11.0` in both images.

`RestateHost` listens on port 9080 here too. An ASP.NET Core app listens on port 8080 in this image, unless you set `ASPNETCORE_HTTP_PORTS`.

## Before you deploy

- Let only your Restate server call the service: see [Request identity](request-identity.md).
- For Restate Cloud, your service needs an address that Restate Cloud can reach, or a tunnel: see [Containers and VMs](https://docs.restate.dev/services/deploy/standalone) in the Restate documentation.
- Give each version its own address: see [Versioning](https://docs.restate.dev/services/versioning) in the Restate documentation.

## When the app stops

Handlers that wait for Restate suspend at once, and Restate continues them on another instance, or on this one after a restart. A step that is executing ends first, and its result is stored.

The app waits for such a step, and for a handler that waits for anything else, at most as long as `HostOptions.ShutdownTimeout` allows. The default is 30 seconds. After that the request is cut off, and Restate runs the step again. So set a timeout that is longer than your longest step.

If your app goes on serving requests for a while after it was told to stop, each attempt ends at its first wait. Handlers still make progress, but with one attempt for each wait. AWS Lambda has no such stop.

## Message size

The SDK rejects a single message over 128 MiB, for example one large value in the state. The Restate server has a lower limit by default, set by `message-size-limit`. You meet the limit of the SDK only if you raise that one.
