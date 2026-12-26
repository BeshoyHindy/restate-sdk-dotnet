using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Microsoft.AspNetCore.Builder;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Wire;

/// <summary>Runs the handler body a test passed in. The input names the body, so tests can run side by side.</summary>
[Service]
public class ScriptedService
{
    internal static readonly ConcurrentDictionary<string, Func<Context, Task<string>>> Scripts = new();

    [Handler]
    public Task<string> Run(Context ctx, string script)
    {
        return Scripts[script](ctx);
    }
}

/// <summary>The keyed counterpart of <see cref="ScriptedService" />.</summary>
[VirtualObject]
public class ScriptedObject
{
    internal static readonly ConcurrentDictionary<string, Func<ObjectContext, Task<string>>> Scripts = new();

    [Handler]
    public Task<string> Run(ObjectContext ctx, string script)
    {
        return Scripts[script](ctx);
    }
}

/// <summary>
///     Plays the server against the real hosts of the SDK: Kestrel over HTTP/2, on a port of its
///     own, and the Lambda handler. Everything it checks is what a server sees on the wire.
/// </summary>
public sealed class WireHost : IAsyncLifetime
{
    private readonly WebApplication _app;
    private readonly HttpClient _http = CreateClient();

    public WireHost() : this(RestateHost.CreateBuilder()
        .AddService<ScriptedService>()
        .AddVirtualObject<ScriptedObject>()
        .WithPort(0)
        .Build())
    {
    }

    /// <summary>Runs an app the test has built, on a port of its own.</summary>
    internal WireHost(WebApplication app)
    {
        _app = app;
    }

    /// <summary>The version of HTTP that the server uses.</summary>
    internal Version Http { get; init; } = HttpVersion.Version20;

    /// <summary>The function that <see cref="LambdaAttemptAsync" /> calls.</summary>
    internal RestateLambdaHandler Lambda { get; init; } = new ScriptedLambda();

    public async Task InitializeAsync()
    {
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    /// <summary>Tells the host to stop, as SIGTERM does.</summary>
    internal void BeginStop()
    {
        _app.Lifetime.StopApplication();
    }

    internal Task StopAsync()
    {
        return _app.StopAsync();
    }

    /// <summary>Registers a handler body and starts the journal of an invocation of it.</summary>
    internal static ServerJournal Invocation(Func<Context, Task<string>> body)
    {
        var script = Guid.NewGuid().ToString();
        ScriptedService.Scripts[script] = body;
        return new ServerJournal(script);
    }

    /// <summary>Registers a keyed handler body and starts the journal of an invocation of it.</summary>
    internal static ServerJournal KeyedInvocation(Func<ObjectContext, Task<string>> body)
    {
        var script = Guid.NewGuid().ToString();
        ScriptedObject.Scripts[script] = body;
        return new ServerJournal(script) { Key = "key" };
    }

    /// <summary>A client with a connection of its own, for a test that needs to know what shares one.</summary>
    internal static HttpClient CreateClient()
    {
        return new HttpClient(new SocketsHttpHandler())
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
    }

    /// <summary>One attempt over HTTP/2 whose request ends after the journal.</summary>
    internal async Task<string> AttemptAsync(ServerJournal journal)
    {
        foreach (var frame in await SendAsync(journal))
            journal.Record(frame);
        return journal.Outcome;
    }

    /// <summary>The frames of one attempt over HTTP/2 whose request ends after the journal.</summary>
    internal async Task<List<Frame>> SendAsync(ServerJournal journal)
    {
        return await PostAsync(journal.BeginAttempt(), PathOf(journal), journal.RequestHeaders, journal.ContentType);
    }

    /// <summary>The frames the SDK answers a whole request body with.</summary>
    internal async Task<List<Frame>> PostAsync(byte[] body, string path = "/invoke/ScriptedService/Run",
        Dictionary<string, string>? headers = null, string contentType = "application/vnd.restate.invocation.v7")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, UrlOf(path))
        {
            Version = Http,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.TryAddWithoutValidation("content-type", contentType);
        foreach (var (name, value) in headers ?? [])
            request.Headers.TryAddWithoutValidation(name, value);
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Frame.ParseAll(await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>One attempt over HTTP/2 whose request stays open until the test closes it.</summary>
    internal async Task<OpenAttempt> OpenAsync(ServerJournal journal, HttpClient? client = null,
        string? path = null)
    {
        var frames = Channel.CreateUnbounded<byte[]>();
        frames.Writer.TryWrite(journal.BeginAttempt());
        using var request = new HttpRequestMessage(HttpMethod.Post, UrlOf(path ?? PathOf(journal)))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new FrameContent(frames.Reader)
        };
        request.Content.Headers.TryAddWithoutValidation("content-type", journal.ContentType);
        var response = await (client ?? _http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new OpenAttempt(journal, frames.Writer, await response.Content.ReadAsStreamAsync());
    }

    /// <summary>
    ///     One attempt through the Lambda handler, which always gets the whole request at once. The
    ///     function has a minute unless the test says otherwise.
    /// </summary>
    internal async Task<string> LambdaAttemptAsync(ServerJournal journal, TimeSpan? timeout = null)
    {
        var response = await Lambda.FunctionHandler(new APIGatewayProxyRequest
        {
            Path = PathOf(journal),
            Headers = new Dictionary<string, string>(journal.RequestHeaders) { ["content-type"] = journal.ContentType },
            Body = Convert.ToBase64String(journal.BeginAttempt()),
            IsBase64Encoded = true
        }, new LambdaContext { RemainingTime = timeout ?? TimeSpan.FromMinutes(1) });
        Assert.Equal(200, response.StatusCode);
        foreach (var frame in Frame.ParseAll(Convert.FromBase64String(response.Body)))
            journal.Record(frame);
        return journal.Outcome;
    }

    private string UrlOf(string path)
    {
        return $"http://localhost:{new Uri(_app.Urls.First()).Port}{path}";
    }

    private static string PathOf(ServerJournal journal)
    {
        return journal.Key.Length > 0 ? "/invoke/ScriptedObject/Run" : "/invoke/ScriptedService/Run";
    }

    private sealed class ScriptedLambda : RestateLambdaHandler
    {
        public override void Register()
        {
            Bind<ScriptedService>();
            Bind<ScriptedObject>();
        }
    }

    private sealed class LambdaContext : ILambdaContext
    {
        public string AwsRequestId => "request";
        public IClientContext ClientContext => null!;
        public string FunctionName => "function";
        public string FunctionVersion => "1";
        public ICognitoIdentity Identity => null!;
        public string InvokedFunctionArn => "arn";
        public ILambdaLogger Logger => null!;
        public string LogGroupName => "group";
        public string LogStreamName => "stream";
        public int MemoryLimitInMB => 128;
        public TimeSpan RemainingTime { get; init; }
    }

    private sealed class FrameContent(ChannelReader<byte[]> frames) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await foreach (var frame in frames.ReadAllAsync())
            {
                await stream.WriteAsync(frame);
                await stream.FlushAsync();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

/// <summary>An attempt whose request is still open, so the test decides what arrives and when.</summary>
internal sealed class OpenAttempt(ServerJournal journal, ChannelWriter<byte[]> request, Stream response) : IDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The frames read so far.</summary>
    public List<Frame> Received { get; } = [];

    public void Dispose()
    {
        CloseRequest();
        response.Dispose();
    }

    /// <summary>Sends a notification the journal already holds.</summary>
    public void Send(Frame notification)
    {
        request.TryWrite(notification.Encode());
    }

    /// <summary>Ends the request, as the server does when its inactivity timeout fires.</summary>
    public void CloseRequest()
    {
        request.TryComplete();
    }

    /// <summary>Drops the connection of the attempt, as the server does when its abort timeout fires.</summary>
    public void Abort()
    {
        response.Dispose();
        // HttpClient resets the stream once the content of the request has ended too.
        request.TryComplete(new IOException("The connection was lost."));
    }

    /// <summary>Reads and records frames up to and including one of the given type.</summary>
    public async Task UntilAsync(MessageType type)
    {
        while (await NextAsync() is { } frame)
            if (frame.Type == type)
                return;
        Assert.Fail($"The attempt ended with '{journal.Outcome}' before it wrote {type}.");
    }

    /// <summary>Reads and records the rest of the response, then ends the request as the server does.</summary>
    public async Task<string> FinishAsync()
    {
        while (await NextAsync() is not null)
        {
        }

        CloseRequest();
        return journal.Outcome;
    }

    private async Task<Frame?> NextAsync()
    {
        var header = new byte[MessageHeader.Size];
        if (await ReadAsync(header) == 0)
            return null;
        var parsed = MessageHeader.Read(header);
        var payload = new byte[parsed.Length];
        if (await ReadAsync(payload) < payload.Length)
            throw new FormatException($"The response ended inside a {parsed.Type} frame.");

        var frame = new Frame(parsed.Type, payload);
        Received.Add(frame);
        if (journal.Record(frame) is { } answer)
            Send(answer);
        return frame;
    }

    private async Task<int> ReadAsync(byte[] buffer)
    {
        using var timeout = new CancellationTokenSource(ReadTimeout);
        return await response.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token);
    }
}
