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

3. Derive a class from `RestateLambdaHandler` and name your services in `Register`. Each service class needs a constructor without parameters.

   ```csharp
   using Restate.Sdk;

   namespace MyFunction;

   public class Handler : RestateLambdaHandler
   {
       public override void Register()
       {
           Bind<GreeterService>();
           Bind<CounterObject>();
       }
   }
   ```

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

## Logs

The SDK writes no logs on Lambda until you pass an `ILoggerFactory`. `ctx.Logger` is silent too. This one writes to the console, which goes to CloudWatch. It needs the package `Microsoft.Extensions.Logging.Console`.

```csharp
using Microsoft.Extensions.Logging;
using Restate.Sdk;

public class Handler : RestateLambdaHandler
{
    public override void Register()
    {
        Bind<GreeterService>();
        UseLoggerFactory(LoggerFactory.Create(logging => logging.AddConsole()));
    }
}
```

## Keys and telemetry

Call `WithIdentityKeys` and `ConfigureTelemetry` in `Register` too. Later calls throw. See [Request identity](request-identity.md) and [Telemetry](telemetry.md).
