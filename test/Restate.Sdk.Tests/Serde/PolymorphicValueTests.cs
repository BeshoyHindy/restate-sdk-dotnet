using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Internal.Serde;
using Restate.Sdk.Internal.StateMachine;
using Restate.Sdk.Tests.Wire;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Serde;

[JsonDerivedType(typeof(Cat), "cat")]
[JsonDerivedType(typeof(Mouse), "mouse")]
[JsonDerivedType(typeof(Fish))]
[JsonDerivedType(typeof(Strict), "strict")]
[JsonDerivedType(typeof(Bag), "bag")]
public abstract record Animal(string Name);

public record Cat(string Name) : Animal(Name);

public record Kitten(string Name) : Cat(Name)
{
    public int Weeks => 3;
}

public record Dog(string Name) : Animal(Name);

public record Fish(string Name) : Animal(Name);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record Strict(string Name) : Animal(Name);

public record Bag(string Name) : Animal(Name)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Rest { get; set; }
}

[JsonConverter(typeof(MouseConverter))]
public record Mouse(string Name) : Animal(Name);

public class MouseConverter : JsonConverter<Mouse>
{
    public override Mouse Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetString()!);

    public override void Write(Utf8JsonWriter writer, Mouse value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Name);
}

[JsonDerivedType(typeof(Bee), "bee")]
public interface IInsect
{
    int Wings { get; }
}

public record Bee(int Wings) : IInsect;

[JsonDerivedType(typeof(string), "wrong")]
public record Misconfigured(int Id);

public record MisconfiguredChild(int Id) : Misconfigured(Id);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Animal))]
[JsonSerializable(typeof(Kitten))]
[JsonSerializable(typeof(Dog))]
[JsonSerializable(typeof(IInsect))]
internal sealed partial class ZooContext : JsonSerializerContext;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Cat))]
internal sealed partial class CatContext : JsonSerializerContext;

[Service]
public class ZooService
{
    [Handler]
    public Task<Animal> GetAnimal(Context ctx) => Task.FromResult<Animal>(new Cat("Tom"));

    [Handler]
    public ValueTask<IInsect?> GetInsect(Context ctx) => ValueTask.FromResult<IInsect?>(new Bee(4));

    [Handler]
    public Task<Animal> GetDog(Context ctx) => Task.FromResult<Animal>(new Dog("Rex"));

    [Handler]
    public Task<Cat> GetCat(Context ctx) => Task.FromResult(new Cat("Tom"));

    [Handler]
    public Task Feed(Context ctx, Animal animal) => Task.CompletedTask;

    [Handler]
    public async Task CallTyped(Context ctx) => await ctx.ServiceClient<IZooServiceClient>().FeedAsync(new Cat("Tom"));

    [Handler]
    public async Task SendTyped(Context ctx) =>
        await ctx.ServiceSendClient<IZooServiceSendClient>().FeedSend(new Cat("Tom"));

    [Handler]
    public async Task CallUntyped(Context ctx) => await ctx.Call<string>("Zoo", "Feed", (object)new Cat("Tom"));

    [Handler]
    public async Task CallFuture(Context ctx) =>
        await ctx.CallFuture<string>("Zoo", "Feed", (object)new Cat("Tom")).GetResult();

    [Handler]
    public async Task SendUntyped(Context ctx) => await ctx.Send("Zoo", "Feed", (object)new Cat("Tom"));

    [Handler]
    public async Task CallAsBase(Context ctx) => await ctx.Call<Animal, string>("Zoo", "Feed", new Cat("Tom"));

    [Handler]
    public async Task SendAsBase(Context ctx) => await ctx.Send<Animal>("Zoo", "Feed", new Cat("Tom"));
}

/// <summary>
///     A result of a declared type with <see cref="JsonDerivedTypeAttribute" /> is written with its discriminator,
///     because the caller needs it to read the base type. A request keeps the form it always had, unless the
///     caller names the base type.
/// </summary>
public class PolymorphicValueTests
{
    private const string Tom = """{"$type":"cat","name":"Tom"}""";

    private static readonly JsonSerializerOptions Reflection =
        RestateJson.Build(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static readonly JsonSerializerOptions SourceGenerated = RestateJson.Build(ZooContext.Default.Options);

    [Theory]
    [InlineData("GetAnimal", Tom)]
    [InlineData("GetInsect", """{"$type":"bee","wings":4}""")]
    [InlineData("GetDog", """{"name":"Rex"}""")]
    [InlineData("GetCat", """{"name":"Tom"}""")] // Its readers know the type, and some refuse a member they do not know.
    public async Task Result_HasTheDiscriminatorOfItsDeclaredType(string handler, string expected)
    {
        var output = Gen.OutputCommandMessage.Parser.ParseFrom(await Written(handler, MessageType.OutputCommand));

        Assert.Equal(expected, output.Value.Content.ToStringUtf8());
    }

    /// <summary>The handler may take the derived type, and its reader may refuse a member it does not know.</summary>
    [Theory]
    [InlineData("CallTyped")]
    [InlineData("CallUntyped")]
    [InlineData("CallFuture")]
    public async Task RequestOfACall_KeepsItsForm(string handler)
    {
        var call = Gen.CallCommandMessage.Parser.ParseFrom(await Written(handler, MessageType.CallCommand));

        Assert.Equal("""{"name":"Tom"}""", call.Parameter.ToStringUtf8());
    }

    [Theory]
    [InlineData("SendTyped")]
    [InlineData("SendUntyped")]
    public async Task RequestOfASend_KeepsItsForm(string handler)
    {
        var send = Gen.OneWayCallCommandMessage.Parser.ParseFrom(await Written(handler, MessageType.OneWayCallCommand));

        Assert.Equal("""{"name":"Tom"}""", send.Parameter.ToStringUtf8());
    }

    [Fact]
    public async Task Request_HasTheDiscriminator_WhenTheCallerNamesTheBaseType()
    {
        var call = Gen.CallCommandMessage.Parser.ParseFrom(await Written("CallAsBase", MessageType.CallCommand));
        var send = Gen.OneWayCallCommandMessage.Parser.ParseFrom(await Written("SendAsBase", MessageType.OneWayCallCommand));

        Assert.Equal(Tom, call.Parameter.ToStringUtf8());
        Assert.Equal(Tom, send.Parameter.ToStringUtf8());
    }

    public static TheoryData<object, string> Results() => new()
    {
        { new Cat("Tom"), Tom },
        { new Strict("Rex"), """{"$type":"strict","name":"Rex"}""" },
        { new Bag("Rex"), """{"$type":"bag","name":"Rex"}""" },
        { new Kitten("Kit"), """{"weeks":3,"name":"Kit"}""" },
        { new Dog("Rex"), """{"name":"Rex"}""" },
        { new Mouse("Jerry"), "\"Jerry\"" }
    };

    [Theory]
    [MemberData(nameof(Results), DisableDiscoveryEnumeration = true)]
    public void Result_IsWrittenAsItsDeclaredType(object value, string expected)
    {
        Assert.Equal(expected, Write(value, Reflection, typeof(Animal)));
        Assert.Equal(expected, Write(value, SourceGenerated, typeof(Animal)));
    }

    /// <summary>These programs write such values without an error, so an error must not appear now.</summary>
    [Fact]
    public void BaseThatJsonCannotUse_ChangesNothing()
    {
        var contextWithoutTheBase = RestateJson.Build(CatContext.Default.Options);

        Assert.Equal("""{"name":"Tom"}""", Write(new Cat("Tom"), contextWithoutTheBase));
        Assert.Equal("""{"name":"Tom"}""", Write(new Cat("Tom"), contextWithoutTheBase, typeof(Animal)));
        Assert.Equal("""{"id":1}""", Write(new MisconfiguredChild(1), Reflection));
        Assert.Equal("""{"id":1}""", Write(new MisconfiguredChild(1), Reflection, typeof(Misconfigured)));
    }

    [Fact]
    public void Lookup_OfTheBase_AllocatesNothing()
    {
        PolymorphicJson.UseBase(typeof(Animal), typeof(Cat), Reflection);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            PolymorphicJson.UseBase(typeof(Animal), typeof(Cat), Reflection);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string Write(object value, JsonSerializerOptions options)
    {
        using var machine = Machine(options);
        return Encoding.UTF8.GetString(machine.SerializeObject(value).Span);
    }

    private static string Write(object value, JsonSerializerOptions options, Type declaredType)
    {
        using var machine = Machine(options);
        return Encoding.UTF8.GetString(machine.SerializeResult(value, declaredType).Span);
    }

    private static InvocationStateMachine Machine(JsonSerializerOptions options)
    {
        return new InvocationStateMachine(
            new ProtocolReader(PipeReader.Create(Stream.Null)), new ProtocolWriter(PipeWriter.Create(Stream.Null)), options);
    }

    private static async Task<byte[]> Written(string name, MessageType type)
    {
        var start = Frame.Of(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("zoo"),
            DebugId = "inv_zoo",
            KnownEntries = 1
        });
        var input = Frame.Of(MessageType.InputCommand, new Gen.InputCommandMessage { Value = new Gen.Value() });

        var service = ServiceDefinitionRegistry.TryGet(typeof(ZooService))!;
        using var response = new MemoryStream();
        await new InvocationHandler().HandleAsync(
            PipeReader.Create(new MemoryStream([.. start.Encode(), .. input.Encode()])), PipeWriter.Create(response),
            service, service.Handlers.Single(handler => handler.Name == name), new Services(),
            ServiceProtocolVersion.V6, CancellationToken.None);

        return Frame.ParseAll(response.ToArray()).Single(frame => frame.Type == type).Payload;
    }

    private sealed class Services : IServiceProvider
    {
        public object GetService(Type serviceType) => new ZooService();
    }
}
