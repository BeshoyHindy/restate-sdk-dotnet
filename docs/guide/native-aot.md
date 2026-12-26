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

3. Publish.

   ```bash
   dotnet publish -c Release
   ```

   This needs the [native build tools](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites) and builds for the computer you are on. For another processor add `-r`, such as `-r linux-arm64`. For another operating system, [build on that system](https://learn.microsoft.com/dotnet/core/deploying/native-aot/cross-compile).

`AddRestateGenerated` registers every public service in the project. `BuildAot` ignores services that you add with `AddService`.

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

Do not set `DefaultIgnoreCondition` to `JsonIgnoreCondition.WhenWritingNull` on your `JsonSerializerContext`. A property that is null would then be left out of the JSON, and get its initial value when it is read.
