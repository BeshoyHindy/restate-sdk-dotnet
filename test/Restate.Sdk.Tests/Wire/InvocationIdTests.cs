using System.IO.Pipelines;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;
using Restate.Sdk.Tests.Identity;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     The SDK logs the invocation id. Restate never sends control characters in one, but another caller
///     could write log lines of its own with them.
/// </summary>
public class InvocationIdTests
{
    [Theory]
    [InlineData("inv_1\nfail: Bank[0]")]
    [InlineData("inv_1\r")]
    [InlineData("inv_1\u001b[2J")]
    [InlineData("inv_1\u0085fail")]
    public async Task IdWithAControlCharacter_IsRefused_AndNotLogged(string id)
    {
        using var log = new CapturingLoggerProvider();

        var frames = await RunAsync(id, log);

        Assert.DoesNotContain(frames, frame => frame.Type == MessageType.OutputCommand);
        var error = Gen.ErrorMessage.Parser.ParseFrom(
            Assert.Single(frames, frame => frame.Type == MessageType.Error).Payload);
        Assert.Equal("The invocation id has control characters", error.Message);
        Assert.NotEmpty(log.Entries);
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("inv_1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NormalId_IsLogged()
    {
        using var log = new CapturingLoggerProvider();

        var frames = await RunAsync("inv_1abc", log);

        Assert.Contains(frames, frame => frame.Type == MessageType.OutputCommand);
        Assert.Contains(log.Entries, entry => entry.Message.Contains("inv_1abc", StringComparison.Ordinal));
    }

    private static async Task<List<Frame>> RunAsync(string id, CapturingLoggerProvider log)
    {
        var start = Frame.Of(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("id"),
            DebugId = id,
            KnownEntries = 1
        });
        var input = Frame.Of(MessageType.InputCommand, new Gen.InputCommandMessage { Value = ServerJournal.Json("a") });
        var handler = new HandlerDefinition
        {
            Name = "Handle",
            IsShared = false,
            Invoker = (_, _, _, _) => Task.FromResult<object?>("done")
        };
        var service = new ServiceDefinition
        {
            Name = "InvocationIds",
            Type = ServiceType.Service,
            Factory = _ => new object(),
            Handlers = [handler]
        };
        using var factory = new LoggerFactory([log]);
        using var response = new MemoryStream();

        await new InvocationHandler(factory).HandleAsync(
            PipeReader.Create(new MemoryStream([.. start.Encode(), .. input.Encode()])), PipeWriter.Create(response),
            service, handler, new NoServices(), ServiceProtocolVersion.V6, CancellationToken.None);

        return Frame.ParseAll(response.ToArray());
    }

    private sealed class NoServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
