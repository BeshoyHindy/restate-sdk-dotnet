[![CI](https://github.com/BeshoyHindy/restate-sdk-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/BeshoyHindy/restate-sdk-dotnet/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Restate.Sdk)](https://www.nuget.org/packages/Restate.Sdk)
[![Documentation](https://img.shields.io/badge/doc-reference-blue)](https://docs.restate.dev)
[![Discord](https://img.shields.io/discord/1128210118216007792?logo=discord)](https://discord.gg/skW3AZ6uGd)
[![Twitter](https://img.shields.io/twitter/follow/restatedev.svg?style=social&label=Follow)](https://twitter.com/intent/follow?screen_name=restatedev)

# Restate .NET SDK

Write .NET services that finish what they start.

[Restate](https://restate.dev/) is a server that calls your handlers and stores the result of each step. Restate names one run of a handler an invocation. If a handler fails or its process stops, Restate runs it again and skips the steps that are done.

This is a community project. The makers of Restate do not maintain it. For their own SDKs, in other languages, see [github.com/restatedev](https://github.com/restatedev). Until version 1.0 the API can change between minor versions.

## Install

Add the SDK to your .NET project:

```shell
dotnet add package Restate.Sdk
```

Add the other packages the same way when you need them:

| Package | Use it to |
|---|---|
| [Restate.Sdk](https://www.nuget.org/packages/Restate.Sdk) | write and host services, and call them from other programs |
| [Restate.Sdk.Testing](https://www.nuget.org/packages/Restate.Sdk.Testing) | test handlers in memory, without a server |
| [Restate.Sdk.Testing.Containers](https://www.nuget.org/packages/Restate.Sdk.Testing.Containers) | test services against a real Restate server in Docker |
| [Restate.Sdk.Lambda](https://www.nuget.org/packages/Restate.Sdk.Lambda) | run services on AWS Lambda |

## Run your first service

You need the [.NET SDK](https://dotnet.microsoft.com/download) 10 or later, [Docker](https://docs.docker.com/get-started/get-docker/) and curl. The commands work in bash, zsh and PowerShell 7.3 or later. On Windows, do not use Command Prompt or an older PowerShell: they change the quotes.

1. Start Restate.

   ```bash
   docker run -d --rm --name restate -p 8080:8080 -p 9070:9070 --add-host host.docker.internal:host-gateway docker.restate.dev/restatedev/restate:1.8.2
   ```

   Without Docker, [install Restate](https://docs.restate.dev/installation), run `restate-server`, and use `http://localhost:9080` as the address in step 5.

2. Create a project.

   ```bash
   dotnet new console -n Greeter
   cd Greeter
   dotnet add package Restate.Sdk
   ```

3. Replace the content of `Program.cs`.

   ```csharp
   using Restate.Sdk;
   using Restate.Sdk.Hosting;

   await RestateHost.CreateBuilder()
       .AddService<Greeter>()
       .Build()
       .RunAsync();

   [Service]
   public class Greeter
   {
       [Handler]
       public async Task<string> Greet(Context ctx, string name)
       {
           // Restate stores the result of Run. When it runs the handler again,
           // Run returns the stored result and does not call your code.
           return await ctx.Run("create greeting", () => $"Hello, {name}!");
       }
   }
   ```

4. Start the service. It listens on port 9080 and keeps this terminal busy.

   ```bash background
   dotnet run
   ```

5. Open a second terminal and tell Restate where the service is. `host.docker.internal` is the name of your computer inside the Restate container.

   ```bash
   curl localhost:9070/deployments -H 'content-type: application/json' -d '{"uri": "http://host.docker.internal:9080"}'
   ```

   Restate answers with the services it found. If it answers `META0003`, it cannot reach the service: check that `dotnet run` is still running and that your firewall lets Docker connect to port 9080.

6. Call the handler through Restate.

   ```bash
   curl localhost:8080/restate/call/Greeter/Greet -H 'content-type: application/json' -d '"World"'
   ```

   ```text
   "Hello, World!"
   ```

Open <http://localhost:9070> to see the invocation and its stored step.

Next: [see how Restate retries a handler](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/getting-started.html). Keep Restate and the service running for it.

To stop here, press Ctrl+C in the first terminal and run `docker stop restate`, which also deletes Restate's data.

## Guides

| Page | What it answers |
|---|---|
| [Service types](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/service-types.html) | Do I need a service, a virtual object or a workflow? |
| [Durable building blocks](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/durable-building-blocks.html) | How do I run a step, call another handler, keep state, or wait for a time, an answer or a signal? |
| [Errors](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/errors.html) | What is retried, what is not, and how do I undo steps? |
| [Hosting](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/hosting.html) | How do I host services in a console app, an ASP.NET Core app or a container? |
| [Client](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/client.html) | How do I call a handler from another program? |
| [Scope and limit key](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/scope-and-limit-key.html) | How do I limit how many invocations run at once? |
| [Testing](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/testing.html) | How do I test a handler, with or without a server? |
| [Request identity](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/request-identity.html) | How do I let only my Restate server call the service? |
| [Telemetry](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/telemetry.html) | Which traces, metrics and logs do I get? |
| [AWS Lambda](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/lambda.html) | How do I run services on Lambda? |
| [Native AOT](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/native-aot.html) | How do I publish a native program? |
| [Diagnostics](https://beshoyhindy.github.io/restate-sdk-dotnet/guide/diagnostics.html) | What does a `RESTATE` warning or error in my build mean? |

The [documentation site](https://beshoyhindy.github.io/restate-sdk-dotnet/) also has the API reference. The [samples](https://github.com/BeshoyHindy/restate-sdk-dotnet/tree/main/samples) are complete programs. For Restate itself, read the [Restate documentation](https://docs.restate.dev/).

## Compatibility

| SDK | Restate server | .NET |
|---|---|---|
| 0.6.3 | 1.7 and later | 10 and later | <!-- x-release-please-version -->

A feature that needs a newer server says so in its guide. The SDK is tested with Restate 1.8 and supports versions 5 to 7 of the service protocol. Restate chooses the version.

## Help and contributions

Report a bug or ask for a feature in the [issues](https://github.com/BeshoyHindy/restate-sdk-dotnet/issues). Report a security problem [privately](https://github.com/BeshoyHindy/restate-sdk-dotnet/security/advisories/new). To change the code, read [CONTRIBUTING.md](https://github.com/BeshoyHindy/restate-sdk-dotnet/blob/main/CONTRIBUTING.md). Ask questions about Restate on its [Discord server](https://discord.gg/skW3AZ6uGd).

## License

[MIT](https://github.com/BeshoyHindy/restate-sdk-dotnet/blob/main/LICENSE)
