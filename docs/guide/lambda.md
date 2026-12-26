# AWS Lambda

1. Create a class library and add the package.

   ```bash
   dotnet new classlib --framework net10.0 -o MyFunction
   cd MyFunction
   dotnet add package Restate.Sdk.Lambda
   ```

2. Add this property to the project file. Without it the build does not write `MyFunction.runtimeconfig.json`, and Lambda cannot start the function.

   ```xml
   <PropertyGroup>
     <GenerateRuntimeConfigurationFiles>true</GenerateRuntimeConfigurationFiles>
   </PropertyGroup>
   ```

3. Delete `Class1.cs` and create `Handler.cs`. Derive a class from `RestateLambdaHandler` and name your services in `Register`. Each service class needs a public constructor without parameters. If the class needs something, such as an `HttpClient`, create it there or in a static field. The SDK creates a new instance for each attempt, and disposes it afterwards if the class is `IDisposable` or `IAsyncDisposable`. Dispose only what the instance created. What a static field holds must stay open for the next attempt.

   ```csharp
   using Restate.Sdk;

   namespace MyFunction;

   public class Handler : RestateLambdaHandler
   {
       public override void Register()
       {
           Bind<GreeterService>();
       }
   }

   [Service]
   public class GreeterService
   {
       [Handler]
       public async Task<string> Greet(Context ctx, string name)
       {
           return await ctx.Run("create greeting", () => $"Hello, {name}!");
       }
   }
   ```

   Add each other service, virtual object or workflow with another `Bind`.

4. Publish, and create the Lambda function from the output.

   ```bash
   dotnet publish -c Release
   ```

   - The runtime is `dotnet10`.
   - The function handler is `MyFunction::MyFunction.Handler::FunctionHandler`: the assembly, the class with its namespace, and the method.
   - You need no `LambdaSerializer` attribute. If your assembly has one, Lambda does not use it for this handler.

5. Publish a version of the function, and register it with its ARN, which ends in the number of the version.

   ```bash
   curl localhost:9070/deployments -H 'content-type: application/json' -d '{"arn": "arn:aws:lambda:eu-central-1:123456789012:function:my-function:1"}'
   ```

   Restate needs the permission to invoke the function: see [AWS Lambda](https://docs.restate.dev/services/deploy/lambda) in the Restate documentation.

## Function URL and API Gateway

Register the ARN if you can. A URL works only if the function gets events in payload format 1.0:

| Registered address | Works |
|---|---|
| ARN of the function | Yes |
| HTTP API with payload format 1.0 | Yes |
| HTTP API with payload format 2.0, the default | No |
| Function URL, which always uses format 2.0 | No |

If the format is wrong, the function answers 404, or 401 if you set identity keys.

## Time limit

AWS stops a function when its timeout is over. The steps that the attempt has finished are then lost, and the next attempt runs them again. If the timeout is too short for them, the handler never ends.

So set a timeout that is longer than all steps between two waits together. A wait, such as `ctx.Sleep` or a call to another handler, ends the attempt and stores the steps before it.

Also pass the token of the run to the code in each step, [as in this example](durable-building-blocks.md#run-a-step). The SDK cancels it half a second before the timeout. If the step then stops, the finished steps are stored, and the next attempt goes on from there. The step that was cut off runs again from its start.

## Size limit

AWS allows 6 MB for the answer of a function, and the SDK sends it as base64. So the results of all steps in one attempt, together with the result of the handler, can have about 4.5 MB. If they have more, the attempt fails and Restate retries it again and again.

The request has the same limit. It holds the input, the state and the results of all earlier steps. Keep large data in a store such as S3, and pass only its key.

## Logs

The SDK writes no logs on Lambda until you pass an `ILoggerFactory`, also when a handler fails. `ctx.Logger` is silent too. This one writes to the console, which goes to CloudWatch, with the invocation id in each entry. It needs the package `Microsoft.Extensions.Logging.Console`.

```csharp
using Microsoft.Extensions.Logging;
using Restate.Sdk;

public class Handler : RestateLambdaHandler
{
    public override void Register()
    {
        Bind<GreeterService>();
        UseLoggerFactory(LoggerFactory.Create(logging => logging.AddJsonConsole(json => json.IncludeScopes = true)));
    }
}
```

## Keys and telemetry

Call `WithIdentityKeys` and `ConfigureTelemetry` in `Register` too. Later calls throw. See [Request identity](request-identity.md) and [Telemetry](telemetry.md).

## Native AOT

A [native](native-aot.md) function is a program instead of a class library.

1. Create a console project and add the packages.

   ```bash
   dotnet new console --framework net10.0 -o MyFunction
   cd MyFunction
   dotnet add package Restate.Sdk.Lambda
   dotnet add package Amazon.Lambda.RuntimeSupport
   ```

2. Add these properties to the project file. Lambda starts the file `bootstrap`. Its system has no ICU library, and without the last property the program stops when it starts.

   ```xml
   <PropertyGroup>
     <PublishAot>true</PublishAot>
     <AssemblyName>bootstrap</AssemblyName>
     <InvariantGlobalization>true</InvariantGlobalization>
   </PropertyGroup>
   ```

3. Write the program. `JsonSerde.Configure` gives the SDK the [types that you list](native-aot.md#which-types-to-list).

   ```csharp
   using System.Text.Json;
   using System.Text.Json.Serialization;
   using Amazon.Lambda.APIGatewayEvents;
   using Amazon.Lambda.RuntimeSupport;
   using Amazon.Lambda.Serialization.SystemTextJson;
   using Restate.Sdk;

   JsonSerde.Configure(AppJsonContext.Default.Options);

   await LambdaBootstrapBuilder
       .Create<APIGatewayProxyRequest, APIGatewayProxyResponse>(
           new Handler().FunctionHandler,
           new SourceGeneratorLambdaJsonSerializer<LambdaJsonContext>())
       .Build()
       .RunAsync();

   public class Handler : RestateLambdaHandler
   {
       public override void Register()
       {
           Bind<Greeter>();
       }
   }

   [Service]
   public class Greeter
   {
       [Handler]
       public async Task<GreetReply> Greet(Context ctx, GreetRequest request)
       {
           var text = await ctx.Run("create greeting", () => $"Hello, {request.Name}!");
           return new GreetReply(text);
       }
   }

   public record GreetRequest(string Name);

   public record GreetReply(string Text);

   [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
   [JsonSerializable(typeof(GreetRequest))]
   [JsonSerializable(typeof(GreetReply))]
   internal partial class AppJsonContext : JsonSerializerContext;

   [JsonSerializable(typeof(APIGatewayProxyRequest))]
   [JsonSerializable(typeof(APIGatewayProxyResponse))]
   internal partial class LambdaJsonContext : JsonSerializerContext;
   ```

4. Build it on the system that Lambda uses, Amazon Linux 2023.

   ```bash
   docker run --rm -v "${PWD}:/src" -w /src public.ecr.aws/sam/build-dotnet10 dotnet publish -c Release -o out
   ```

5. Create the Lambda function from `out/bootstrap`, with the runtime `provided.al2023` and the architecture of your computer. Then publish a version and register it as above.
