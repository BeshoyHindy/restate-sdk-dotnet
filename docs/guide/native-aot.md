# Native AOT

A native program starts fast and needs no .NET runtime. It also has no reflection, so the source generators have to write the code for your services and for their JSON.

1. Switch it on in the project file.

   ```xml
   <PropertyGroup>
     <PublishAot>true</PublishAot>
   </PropertyGroup>
   ```

2. List your types in a `JsonSerializerContext`, and build the host with `BuildAot`.

   ```csharp
   using System.Text.Json;
   using System.Text.Json.Serialization;
   using Restate.Sdk;
   using Restate.Sdk.Generated;
   using Restate.Sdk.Hosting;

   await RestateHost.CreateBuilder()
       .BuildAot(services => services.AddRestateGenerated(AppJsonContext.Default))
       .RunAsync();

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
   ```

   Keep the line with `JsonSerializerDefaults.Web`. Without it the names in the JSON change from `name` to `Name`, and values that are stored already read as empty, without an error.

3. Publish.

   ```bash
   dotnet publish -c Release
   ```

   This needs the [native build tools](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites) and builds for the computer you are on. For another processor add `-r`, such as `-r linux-arm64`. For another operating system, [build on that system](https://learn.microsoft.com/dotnet/core/deploying/native-aot/cross-compile).

`AddRestateGenerated` registers every public service in the project. For services in another project, see [Services in a library](#services-in-a-library). `BuildAot` ignores services that you add with `AddService`.

For AWS Lambda, see [Native AOT on Lambda](lambda.md#native-aot).

The [NativeAotGreeter sample](https://github.com/BeshoyHindy/restate-sdk-dotnet/tree/main/samples/NativeAotGreeter) is a complete project.

## Which types to list

List every type that becomes JSON: the input and output of each handler, the requests and results of the handlers you call, the result of each `Run`, the values in the state, and the values of awakeables, signals and promises.

You can leave out the types that the SDK lists itself:

- `string`, `char`, `bool` and `Guid`
- `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `float`, `double` and `decimal`
- `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly` and `TimeSpan`
- the nullable forms of these, such as `int?`
- `string[]`, `byte[]`, `JsonElement`, `Uri` and `Version`

The build does not report a missing type. The attempt that uses it fails, and Restate retries it. The log names the type: `JsonTypeInfo metadata for type 'GreetReply' was not provided`.

For a type with `[JsonDerivedType]`, list the base type: `[JsonSerializable(typeof(Animal))]`. The JSON of a derived type then says which one it is. Also list a derived type that no attribute names.

Do not set `DefaultIgnoreCondition` to `JsonIgnoreCondition.WhenWritingNull` on your `JsonSerializerContext`. A property that is null would then be left out of the JSON, and get its initial value when it is read.

## Services in a library

Each project has its own `AddRestateGenerated`, and other projects cannot see it. So give the library a public method that calls it.

```csharp
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Restate.Sdk;
using Restate.Sdk.Generated;

namespace Warehouse;

public static class WarehouseServices
{
    public static IServiceCollection AddWarehouse(this IServiceCollection services, JsonSerializerContext json) =>
        services.AddRestateGenerated(json);
}

[Service]
public class PackingService
{
    [Handler]
    public Task<string> Pack(Context ctx, PackRequest request) => Task.FromResult($"{request.Item} packed");
}

public record PackRequest(string Item);
```

In the program, call it in `BuildAot`: `services => services.AddWarehouse(AppJsonContext.Default)`. If the program has services of its own, also call `services.AddRestateGenerated(AppJsonContext.Default)`.

**Use one `JsonSerializerContext` for the whole program**, and list the types of the library in it too. The context of the last call replaces the others. A type that is only in another one is then missing, and Restate retries each invocation that needs it.

## Trimming

`Build()` does not support `PublishTrimmed`. It finds your classes with reflection, and trimming removes what only reflection uses. Publishing gives warning IL2026, and then every invocation fails and is retried. Publish a native program with `BuildAot`, or do not trim.
