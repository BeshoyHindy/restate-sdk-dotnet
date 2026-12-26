using System.IO.Pipelines;
using System.Text;
using Google.Protobuf;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Discovery;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Tests.Wire;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Handlers;

public enum Size
{
    Small,
    Large
}

public record Parcel(string Label);

[Service]
public class OptionalInputService
{
    [Handler]
    public Task<string> Nullable(Context ctx, string? text) => Task.FromResult(text ?? "null");

    [Handler]
    public Task<string> NullableNumber(Context ctx, int? number) => Task.FromResult(number is null ? "null" : $"{number}");

    [Handler]
    public Task<string> NullableRecord(Context ctx, Parcel? parcel) => Task.FromResult(parcel?.Label ?? "null");

    [Handler]
    public Task<string> Text(Context ctx, string text = "a default") => Task.FromResult(text);

    [Handler]
    public Task<string> NullableText(Context ctx, string? text = "default") => Task.FromResult(text ?? "null");

    [Handler]
    public Task<string> Number(Context ctx, int number = 7) => Task.FromResult($"{number}");

    [Handler]
    public Task<string> Enum(Context ctx, Size size = Size.Large) => Task.FromResult($"{size}");

    [Handler]
    public Task<string> Struct(Context ctx, Guid id = default) => Task.FromResult($"{id:N}");

    [Handler]
    public Task<string> Token(Context ctx, int number = 7, CancellationToken @event = default) =>
        Task.FromResult($"{number} {@event.CanBeCanceled}");

    [Handler]
    public Task<string> Required(Context ctx, string text) => Task.FromResult(text);

    [Handler]
    public Task<string> RequiredNumber(Context ctx, int number) => Task.FromResult($"{number}");
}

/// <summary>A handler whose parameter is nullable or has a default value can be called without a value.</summary>
public class OptionalInputTests
{
    [Theory]
    [InlineData("Nullable", "null")]
    [InlineData("NullableNumber", "null")]
    [InlineData("NullableRecord", "null")]
    [InlineData("Text", "a default")]
    [InlineData("NullableText", "default")]
    [InlineData("Number", "7")]
    [InlineData("Enum", "Large")]
    [InlineData("Struct", "00000000000000000000000000000000")]
    [InlineData("Token", "7 True")]
    public async Task WithoutAValue_GetsNullOrTheDefault(string handler, string expected)
    {
        Assert.Equal($"output \"{expected}\"", await Invoke(handler, ""));
        Assert.Equal($"output \"{expected}\"", await Invoke(handler, "null"));
        Assert.Equal($"output \"{expected}\"", await Invoke(handler, " null\n"));
    }

    [Theory]
    [InlineData("Nullable", "\"a\"", "a")]
    [InlineData("NullableRecord", "{\"label\":\"a\"}", "a")]
    [InlineData("Text", "\"a\"", "a")]
    [InlineData("Number", "0", "0")]
    [InlineData("Token", "1", "1 True")]
    public async Task WithAValue_GetsTheValue(string handler, string body, string expected)
    {
        Assert.Equal($"output \"{expected}\"", await Invoke(handler, body));
    }

    [Theory]
    [InlineData("Required", "")]
    [InlineData("Required", "null")]
    [InlineData("RequiredNumber", "")]
    [InlineData("RequiredNumber", "null")]
    [InlineData("Number", "nope")]
    [InlineData("Number", "\"a\"")]
    public async Task ValueThatIsMissingOrWrong_Fails(string handler, string body)
    {
        Assert.Equal("failed 400", await Invoke(handler, body));
    }

    [Fact]
    public void Discovery_SaysThatTheBodyIsOptional()
    {
        var service = ServiceDefinitionRegistry.TryGet(typeof(OptionalInputService))!;

        var required = service.Handlers
            .Select(handler => HandlerManifest.FromDefinition(handler, service.Type))
            .Where(handler => handler.Input.Required == true)
            .Select(handler => handler.Name);

        Assert.Equal(["Required", "RequiredNumber"], required);
    }

    /// <summary>A library that an earlier version compiled. It cannot read an empty body.</summary>
    [Fact]
    public void Discovery_OfAnEarlierVersion_SaysThatTheBodyIsRequired()
    {
        var handler = new HandlerDefinition
        {
            Name = "Handle",
            IsShared = false,
            HasInput = true,
            Invoker = static (_, _, _, _) => Task.FromResult<object?>(null),
            InputDeserializer = static _ => throw new InvalidOperationException("Discovery must not read an input.")
        };

        Assert.True(HandlerManifest.FromDefinition(handler, ServiceType.Service).Input.Required);
    }

    private static async Task<string> Invoke(string name, string body)
    {
        var start = Frame.Of(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("optional"),
            DebugId = "inv_optional",
            KnownEntries = 1
        });
        var input = Frame.Of(MessageType.InputCommand, new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFromUtf8(body) }
        });

        var service = ServiceDefinitionRegistry.TryGet(typeof(OptionalInputService))!;
        using var response = new MemoryStream();
        await new InvocationHandler().HandleAsync(
            PipeReader.Create(new MemoryStream([.. start.Encode(), .. input.Encode()])), PipeWriter.Create(response),
            service, service.Handlers.Single(handler => handler.Name == name), new Services(),
            ServiceProtocolVersion.V6, CancellationToken.None);

        var journal = new ServerJournal("");
        foreach (var frame in Frame.ParseAll(response.ToArray()))
            journal.Record(frame);
        return journal.Outcome;
    }

    private sealed class Services : IServiceProvider
    {
        public object GetService(Type serviceType) => new OptionalInputService();
    }
}
