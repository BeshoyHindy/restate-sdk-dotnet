# AWS Lambda

Deploy handlers as Lambda functions with the `Restate.Sdk.Lambda` package.

Create a class library and add the package:

```bash
dotnet new classlib --framework net10.0 -o MyFunction
cd MyFunction
dotnet add package Restate.Sdk.Lambda
```

Add this property to the project file. It writes the runtime configuration file, without which
Lambda cannot start the function:

```xml
<GenerateRuntimeConfigurationFiles>true</GenerateRuntimeConfigurationFiles>
```

Derive from `RestateLambdaHandler` and bind your services:

```csharp
using Restate.Sdk;

public class Handler : RestateLambdaHandler
{
    public override void Register()
    {
        Bind<GreeterService>();
        Bind<CounterObject>();
    }
}
```

Create the function on the `dotnet10` runtime from the output of `dotnet publish -c Release`, with
the function handler `MyFunction::YourNamespace.Handler::FunctionHandler`. The adapter brings the
JSON serializer for the Lambda event, so your project needs no `LambdaSerializer` attribute. If your
assembly has one, Lambda does not use it for this handler.

Register a published version of the function by its ARN, which ends in the version number:

```bash
restate deployments register arn:aws:lambda:eu-central-1:123456789012:function:my-function:1
```

The adapter uses Restate's REQUEST_RESPONSE invocation mode. The
[Restate documentation](https://docs.restate.dev/services/deploy/lambda) explains how to let
Restate invoke the function.
