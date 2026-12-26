using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Google.Protobuf;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Lambda;

[Service(Name = "LambdaProbe")]
public class LambdaProbeService
{
    [Handler]
    public Task<int> Length(Context ctx, string text) => Task.FromResult(text.Length);

    [Handler]
    public Task<string> Fill(Context ctx, int length) => Task.FromResult(new string('x', length));

    [Handler]
    public async Task<string> FillInRun(Context ctx, int length)
    {
        var filled = await ctx.Run("fill", () => new string('x', length));
        return await ctx.Run("measure", () => $"length {filled.Length}");
    }

    [Handler]
    public async Task StepThatWaitsForItsToken(Context ctx)
    {
        await ctx.Run("finished", () => 1);
        await ctx.Run("cut off", run => Task.Delay(Timeout.Infinite, run.CancellationToken));
    }

    [Handler]
    public Task<string> Discover(Context ctx) => Task.FromResult("found");
}

/// <summary>Supplies its own dependency, because the Lambda adapter has no container to do it.</summary>
[Service(Name = "LambdaGreeter")]
public class LambdaGreeterService(string greeting)
{
    public LambdaGreeterService() : this("Hello")
    {
    }

    [Handler]
    public Task<string> Greet(Context ctx, string name) => Task.FromResult($"{greeting}, {name}!");
}

/// <summary>Counts how often its instances are created and disposed.</summary>
public abstract class LambdaDisposeProbe
{
    internal static readonly ConcurrentDictionary<Type, (int Created, int Disposed)> Counts = new();

    protected LambdaDisposeProbe()
    {
        Counts.AddOrUpdate(GetType(), (1, 0), (_, count) => (count.Created + 1, count.Disposed));
    }

    protected void CountDispose()
    {
        Counts.AddOrUpdate(GetType(), (0, 1), (_, count) => (count.Created, count.Disposed + 1));
    }

    protected static async Task<string> RunAsync(Context ctx, string outcome)
    {
        await Task.Yield();
        return outcome switch
        {
            "suspend" => await ctx.Awakeable<string>().Value,
            "fail" => throw new InvalidOperationException("The attempt fails."),
            _ => outcome
        };
    }
}

[Service]
public sealed class LambdaDisposableService : LambdaDisposeProbe, IDisposable
{
    public void Dispose() => CountDispose();

    [Handler]
    public Task<string> Run(Context ctx, string outcome) => RunAsync(ctx, outcome);
}

/// <summary>Has both interfaces. Like a container, the SDK calls only the asynchronous one.</summary>
[Service]
public sealed class LambdaAsyncDisposableService : LambdaDisposeProbe, IAsyncDisposable, IDisposable
{
    public void Dispose() => throw new InvalidOperationException("DisposeAsync comes first.");

    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        CountDispose();
    }

    [Handler]
    public Task<string> Run(Context ctx, string outcome) => RunAsync(ctx, outcome);
}

[Service]
public sealed class LambdaFailingDisposeService : LambdaDisposeProbe, IDisposable
{
    public void Dispose()
    {
        CountDispose();
        throw new InvalidOperationException("The clean-up fails.");
    }

    [Handler]
    public Task<string> Run(Context ctx, string outcome) => RunAsync(ctx, outcome);
}

/// <summary>Whole invocations through <see cref="RestateLambdaHandler.FunctionHandler" />.</summary>
public class LambdaInvocationTests
{
    private const int OneMegabyte = 1024 * 1024;

    [Fact]
    public async Task RequestOfOneMegabyte_ReachesTheHandler()
    {
        var frames = await Invoke("LambdaProbe/Length", new string('x', OneMegabyte));

        Assert.Equal(OneMegabyte, Output<int>(frames));
    }

    [Fact]
    public async Task OutputOfOneMegabyte_IsReturned()
    {
        var frames = await Invoke("LambdaProbe/Fill", OneMegabyte);

        Assert.Equal(OneMegabyte, Output<string>(frames).Length);
    }

    [Fact]
    public async Task RunResultOfOneMegabyte_IsReturned()
    {
        var frames = await Invoke("LambdaProbe/FillInRun", OneMegabyte);

        var first = frames.First(frame => frame.Type == MessageType.ProposeRunCompletion);
        var result = Gen.ProposeRunCompletionMessage.Parser.ParseFrom(first.Payload);
        Assert.Equal(OneMegabyte, JsonSerializer.Deserialize<string>(result.Value.Span)!.Length);
    }

    [Fact]
    public async Task TimeRunsOut_StepWatchesItsToken_FinishedStepsAreReturned()
    {
        var frames = await Invoke("LambdaProbe/StepThatWaitsForItsToken", "", remaining: TimeSpan.FromSeconds(1.5));

        // The second step has no result, so the next attempt runs it again.
        Assert.Equal(
            [
                MessageType.RunCommand, MessageType.ProposeRunCompletion, MessageType.RunCommand,
                MessageType.Error, MessageType.End
            ],
            frames.Select(frame => frame.Type));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api/v1")]
    public async Task HandlerNamedDiscover_Runs(string prefix)
    {
        var frames = await Invoke("LambdaProbe/Discover", "", prefix);

        Assert.Equal("found", Output<string>(frames));
    }

    [Theory]
    [InlineData("/discover")]
    [InlineData("/Discover")]
    [InlineData("/api/v1/discover")]
    [InlineData("/invoke/discover")]
    public async Task DiscoveryPath_ReturnsTheManifest(string path)
    {
        var response = await new Function().FunctionHandler(
            new APIGatewayProxyRequest { Path = path }, new FakeLambdaContext());

        Assert.Equal(200, response.StatusCode);
        Assert.Contains("LambdaProbe", response.Body, StringComparison.Ordinal);
    }

    // Function URLs send this format, and so do HTTP APIs by default. It has rawPath instead of path.
    [Theory]
    [InlineData("/discover")]
    [InlineData("/invoke/LambdaProbe/Length")]
    public async Task EventInPayloadFormat2_Gets404ThatNamesTheReason(string path)
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes(
            $$"""{"version":"2.0","routeKey":"$default","rawPath":"{{path}}","headers":{},"isBase64Encoded":false}"""));

        var response = await new Function().FunctionHandler(
            new DefaultLambdaJsonSerializer().Deserialize<APIGatewayProxyRequest>(json), new FakeLambdaContext());

        Assert.Equal(404, response.StatusCode);
        Assert.Contains("Payload format 2.0", response.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("%%%")]
    [InlineData("AAA")]
    [InlineData("AA==AA==")]
    public async Task BodyThatIsNotBase64_Gets400(string body)
    {
        var response = await new Function().FunctionHandler(
            new APIGatewayProxyRequest
            {
                Path = "/invoke/LambdaProbe/Length",
                Headers = new Dictionary<string, string>
                {
                    ["content-type"] = "application/vnd.restate.invocation.v6"
                },
                Body = body,
                IsBase64Encoded = true
            },
            new FakeLambdaContext());

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("The body is not valid base64", response.Body);
    }

    [Fact]
    public async Task ServiceWithConstructorDependencies_IsCreatedByItsParameterlessConstructor()
    {
        var frames = await Invoke("LambdaGreeter/Greet", "World");

        Assert.Equal("Hello, World!", Output<string>(frames));
    }

    [Theory]
    [InlineData("done", nameof(MessageType.OutputCommand))]
    [InlineData("suspend", nameof(MessageType.Suspension))]
    [InlineData("fail", nameof(MessageType.Error))]
    public async Task DisposableService_IsDisposedAfterEachAttempt(string outcome, string expected)
    {
        foreach (var service in new[] { typeof(LambdaDisposableService), typeof(LambdaAsyncDisposableService) })
        {
            LambdaDisposeProbe.Counts.TryRemove(service, out _);

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var frames = await Invoke($"{service.Name}/Run", outcome);

                Assert.Contains(frames, frame => frame.Type.ToString() == expected);
                Assert.Equal((attempt, attempt), LambdaDisposeProbe.Counts[service]);
            }
        }
    }

    [Fact]
    public async Task ServiceThatFailsToDispose_TheAnswerIsReturned()
    {
        LambdaDisposeProbe.Counts.TryRemove(typeof(LambdaFailingDisposeService), out _);

        var frames = await Invoke("LambdaFailingDisposeService/Run", "done");

        Assert.Equal("done", Output<string>(frames));
        Assert.Equal((1, 1), LambdaDisposeProbe.Counts[typeof(LambdaFailingDisposeService)]);
    }

    /// <summary>
    ///     AWS takes the serializer from the method, then from the assembly of the function's own
    ///     class, and does not look at the SDK's assembly.
    /// </summary>
    [Fact]
    public async Task Function_NeedsNoSerializerAttributeOfItsOwn()
    {
        var attribute = typeof(Function).GetMethod(nameof(Function.FunctionHandler))!
                            .GetCustomAttribute<LambdaSerializerAttribute>()
                        ?? typeof(Function).Assembly.GetCustomAttribute<LambdaSerializerAttribute>();
        Assert.NotNull(attribute);
        var serializer = (ILambdaSerializer)Activator.CreateInstance(attribute.SerializerType)!;

        using var request = new MemoryStream(Encoding.UTF8.GetBytes("{\"path\":\"/discover\"}"));
        var response = await new Function().FunctionHandler(
            serializer.Deserialize<APIGatewayProxyRequest>(request), new FakeLambdaContext());
        using var written = new MemoryStream();
        serializer.Serialize(response, written);

        using var json = JsonDocument.Parse(written.ToArray());
        Assert.Equal(200, json.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains("LambdaProbe", json.RootElement.GetProperty("body").GetString(), StringComparison.Ordinal);
    }

    private static T Output<T>(List<(MessageType Type, byte[] Payload)> frames)
    {
        var output = Assert.Single(frames, frame => frame.Type == MessageType.OutputCommand);
        var message = Gen.OutputCommandMessage.Parser.ParseFrom(output.Payload);
        return JsonSerializer.Deserialize<T>(message.Value.Content.Span)!;
    }

    /// <summary>
    ///     Sends the first attempt of an invocation and returns the frames of the response. The
    ///     function has a minute to answer, so one that waits for its deadline fails the test.
    /// </summary>
    private static async Task<List<(MessageType Type, byte[] Payload)>> Invoke<TInput>(
        string target, TInput input, string prefix = "", TimeSpan? remaining = null)
    {
        var start = new Gen.StartMessage { Id = ByteString.CopyFromUtf8("inv-1"), DebugId = "inv-1", KnownEntries = 1 };
        var command = new Gen.InputCommandMessage
        {
            Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(input)) }
        };
        using var body = new MemoryStream();
        Write(body, MessageType.Start, start);
        Write(body, MessageType.InputCommand, command);

        var response = await new Function().FunctionHandler(
                new APIGatewayProxyRequest
                {
                    Path = $"{prefix}/invoke/{target}",
                    Headers = new Dictionary<string, string>
                    {
                        ["content-type"] = "application/vnd.restate.invocation.v6"
                    },
                    Body = Convert.ToBase64String(body.ToArray()),
                    IsBase64Encoded = true
                },
                new FakeLambdaContext { RemainingTime = remaining ?? TimeSpan.FromMinutes(1) })
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(200, response.StatusCode);
        Assert.True(response.IsBase64Encoded, response.Body);
        return Read(Convert.FromBase64String(response.Body));
    }

    private static void Write(MemoryStream stream, MessageType type, IMessage message)
    {
        var payload = message.ToByteArray();
        Span<byte> header = stackalloc byte[MessageHeader.Size];
        MessageHeader.Create(type, MessageFlags.None, (uint)payload.Length).Write(header);
        stream.Write(header);
        stream.Write(payload);
    }

    private static List<(MessageType Type, byte[] Payload)> Read(ReadOnlySpan<byte> body)
    {
        var frames = new List<(MessageType, byte[])>();
        while (body.Length > 0)
        {
            var header = MessageHeader.Read(body);
            body = body[MessageHeader.Size..];
            frames.Add((header.Type, body[..(int)header.Length].ToArray()));
            body = body[(int)header.Length..];
        }

        return frames;
    }

    private sealed class Function : RestateLambdaHandler
    {
        public override void Register()
        {
            Bind<LambdaProbeService>();
            Bind<LambdaGreeterService>();
            Bind<LambdaDisposableService>();
            Bind<LambdaAsyncDisposableService>();
            Bind<LambdaFailingDisposeService>();
        }
    }

    private sealed class FakeLambdaContext : ILambdaContext
    {
        public string AwsRequestId => "test-request";
        public IClientContext ClientContext => null!;
        public string FunctionName => "test-function";
        public string FunctionVersion => "1";
        public ICognitoIdentity Identity => null!;
        public string InvokedFunctionArn => "arn:aws:lambda:test";
        public ILambdaLogger Logger { get; } = new FakeLambdaLogger();
        public string LogGroupName => "test-group";
        public string LogStreamName => "test-stream";
        public int MemoryLimitInMB => 128;
        public TimeSpan RemainingTime { get; init; } = TimeSpan.FromMinutes(1);
    }

    private sealed class FakeLambdaLogger : ILambdaLogger
    {
        public void Log(string message) => Console.Write(message);

        public void LogLine(string message) => Console.WriteLine(message);
    }
}
