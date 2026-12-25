# Native AOT

For ahead-of-time compiled deployments with minimal startup time and memory footprint, use
`BuildAot` with the source-generated registration:

```csharp
using System.Text.Json.Serialization;
using Restate.Sdk.Generated;
using Restate.Sdk.Hosting;

await RestateHost.CreateBuilder()
    .BuildAot(services => services.AddRestateGenerated(AppJsonContext.Default))
    .RunAsync();

[JsonSerializable(typeof(GreetRequest))]
[JsonSerializable(typeof(GreetResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class AppJsonContext : JsonSerializerContext;
```

List every type of your own that a handler takes or returns, or that goes through `Run`, `Get`,
`Set`, `Call` or `Send`. The publish does not report a type that is missing: the invocation fails
when it first uses the type, with an error that names it, and is retried. The SDK brings the
metadata for `string`, `string[]`, `byte[]`, `JsonElement`, the numeric types `byte`, `short`,
`int`, `long`, `float`, `double` and `decimal`, and `bool`, `Guid`, `DateTime`, `DateTimeOffset`,
`DateOnly`, `TimeOnly` and `TimeSpan`.

Publish as a self-contained NativeAOT binary:

```bash
dotnet publish -c Release -r linux-x64
```

The source generator emits `AddRestateGenerated()`, which registers every service of the project
without reflection. See the
[NativeAotGreeter](https://github.com/BeshoyHindy/restate-sdk-dotnet/tree/main/samples/NativeAotGreeter)
sample for a complete working example.

Do not set `DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull` in your
`JsonSerializerContext`. With it, a property set to null is left out and reads back with its
initial value.

> **Tip**: Set `<PublishAot>true</PublishAot>` in your `.csproj` to enable AOT compilation.
