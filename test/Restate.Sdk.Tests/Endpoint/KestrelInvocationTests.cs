using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Endpoint;

[Service]
public class KestrelInvocationService
{
    internal static readonly TaskCompletionSource Aborted = new();

    [Handler]
    public Task ReportAborted(Context ctx)
    {
        ctx.Aborted.Register(Aborted.SetResult);
        return Task.CompletedTask;
    }

    [Handler]
    public async Task<string> Wait(Context ctx, int milliseconds)
    {
        await Task.Delay(milliseconds, ctx.Aborted);
        return "waited";
    }

    [Handler]
    public Task<int> Length(Context ctx, string input)
    {
        return Task.FromResult(input.Length);
    }
}

/// <summary>
///     Drives <c>MapRestate()</c> on a real Kestrel, over HTTP/2 the way Restate does: the request stays
///     open until the response has ended. TestServer has neither Kestrel's limits nor its streams.
/// </summary>
public class KestrelInvocationTests
{
    [Fact]
    public async Task Invoke_RequestIdlePastTheDataRateGracePeriod_CompletesTheInvocation()
    {
        await using var app = await StartAsync(limits =>
            limits.MinRequestBodyDataRate = new MinDataRate(240, TimeSpan.FromSeconds(1.1)));
        using var client = CreateClient(app);

        var frames = await InvokeAsync(client, "Wait", 4000);

        Assert.Equal([MessageType.OutputCommand, MessageType.End], frames);
    }

    [Fact]
    public async Task Invoke_InputAboveTheBodySizeLimit_IsAcceptedWhileOtherRoutesKeepTheLimit()
    {
        await using var app = await StartAsync(limits => limits.MaxRequestBodySize = 1024);
        using var client = CreateClient(app);
        var input = new string('x', 10_000);

        var frames = await InvokeAsync(client, "Length", input);
        using var other = await client.PostAsync(new Uri("/other", UriKind.Relative), new StringContent(input));

        Assert.Equal([MessageType.OutputCommand, MessageType.End], frames);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, other.StatusCode);
    }

    // When the endpoint gives up a request that is still open, Kestrel resets its stream, so the client
    // never ends it. Kestrel counts such a stream for 5 seconds more, and refuses every new stream on a
    // connection that counts more than 200.
    [Fact]
    public async Task Invoke_ManyInvocationsOnOneConnection_NoneIsRefused()
    {
        await using var app = await StartAsync();
        using var client = CreateClient(app);

        var invocations = Enumerable.Range(0, 16).Select(async _ =>
        {
            for (var i = 0; i < 30; i++)
                Assert.Equal(
                    [MessageType.OutputCommand, MessageType.End],
                    await InvokeAsync(client, "Length", "x"));
        });

        await Task.WhenAll(invocations);
    }

    [Fact]
    public async Task Invoke_RequestThatNeverEnds_IsGivenUpAfterTheResponse()
    {
        var requestDone = new TaskCompletionSource();
        await using var app = await StartAsync(onInvocationDone: requestDone.SetResult);
        using var client = CreateClient(app);
        using var content = new InvocationContent("", Task.Delay(Timeout.Infinite));

        using var response = await client.PostAsync(
            new Uri($"/invoke/{nameof(KestrelInvocationService)}/ReportAborted", UriKind.Relative), content);
        var frames = ReadFrameTypes(await response.Content.ReadAsByteArrayAsync());

        // The caller has its answer, and work the handler left behind knows that the attempt is over,
        // while the endpoint still waits for the end of the request.
        Assert.Equal([MessageType.OutputCommand, MessageType.End], frames);
        await KestrelInvocationService.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(requestDone.Task.IsCompleted);
        await requestDone.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // Whether a lost connection then ends cannot be tested on one machine: its own system answers the probes.
    [Theory]
    [InlineData("1.1", HttpProtocols.Http1)]
    [InlineData("2.0", HttpProtocols.Http2)]
    public async Task Invoke_TurnsOnTcpKeepAlive(string version, HttpProtocols protocol)
    {
        Socket? connection = null;
        await using var app = await StartAsync(protocol: protocol, onConnection: socket => connection = socket);
        using var client = CreateClient(app);
        client.DefaultRequestVersion = Version.Parse(version);

        using var other = await client.PostAsync(new Uri("/other", UriKind.Relative), new StringContent(""));
        var before = ReadKeepAlive(connection!);
        await InvokeAsync(client, "Length", "x");

        Assert.False(before.On);
        Assert.Equal((true, 30), ReadKeepAlive(connection!));
    }

    [Fact]
    public async Task Invoke_AppTurnedOnTcpKeepAlive_ItsSettingsStay()
    {
        Socket? connection = null;
        await using var app = await StartAsync(onConnection: socket =>
        {
            connection = socket;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 77);
        });
        using var client = CreateClient(app);

        await InvokeAsync(client, "Length", "x");

        Assert.Equal((true, 77), ReadKeepAlive(connection!));
    }

    [Fact]
    public async Task Invoke_OverAUnixSocket_CompletesTheInvocation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sock");
        await using var app = await StartAsync(unixSocket: path);
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
        };
        using var client = CreateClient(new Uri("http://localhost"), handler);

        Assert.Equal([MessageType.OutputCommand, MessageType.End], await InvokeAsync(client, "Length", "x"));
    }

    // An app that calls UseRouting itself can place it after the timeouts.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invoke_LongerThanTheDefaultRequestTimeout_CompletesTheInvocation(bool routingIsLast)
    {
        await using var app = await StartAsync(
            configureServices: services => services.AddRequestTimeouts(timeouts =>
                timeouts.DefaultPolicy = new RequestTimeoutPolicy { Timeout = TimeSpan.FromMilliseconds(100) }),
            configureApp: app =>
            {
                app.UseRequestTimeouts();
                if (routingIsLast)
                    app.UseRouting();
            });
        using var client = CreateClient(app);

        var frames = await InvokeAsync(client, "Wait", 1000);

        Assert.Equal([MessageType.OutputCommand, MessageType.End], frames);
    }

    [Fact]
    public async Task Invoke_LongerThanARequestTimeoutSetForTheseRoutes_EndsTheAttempt()
    {
        await using var app = await StartAsync(
            configureServices: services => services.AddRequestTimeouts(),
            configureApp: app => app.UseRequestTimeouts(),
            mapTo: app =>
            {
                var group = app.MapGroup("");
                group.WithRequestTimeout(TimeSpan.FromMilliseconds(100));
                return group;
            });
        using var client = CreateClient(app);

        var frames = await InvokeAsync(client, "Wait", 10_000);

        Assert.Equal([MessageType.Error, MessageType.End], frames);
    }

    private static (bool On, int IdleSeconds) ReadKeepAlive(Socket socket)
    {
        return ((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)! != 0,
            (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
    }

    private static async Task<WebApplication> StartAsync(
        Action<KestrelServerLimits>? configureLimits = null,
        Action? onInvocationDone = null,
        Action<Socket>? onConnection = null,
        HttpProtocols protocol = HttpProtocols.Http2,
        string? unixSocket = null,
        Action<IServiceCollection>? configureServices = null,
        Action<WebApplication>? configureApp = null,
        Func<WebApplication, IEndpointRouteBuilder>? mapTo = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
        {
            if (unixSocket is null)
                options.Listen(IPAddress.Loopback, 0, Configure);
            else
                options.ListenUnixSocket(unixSocket, Configure);
            configureLimits?.Invoke(options.Limits);

            void Configure(ListenOptions listen)
            {
                listen.Protocols = protocol;
                listen.Use(next => connection =>
                {
                    onConnection?.Invoke(connection.Features.GetRequiredFeature<IConnectionSocketFeature>().Socket);
                    return next(connection);
                });
            }
        });
        builder.Services.AddRestate(options => options.AddService<KestrelInvocationService>());
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            await next(context);
            onInvocationDone?.Invoke();
        });
        configureApp?.Invoke(app);
        (mapTo?.Invoke(app) ?? app).MapRestate();
        app.MapPost("/other", (HttpRequest request) => request.Body.CopyToAsync(Stream.Null));
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app)
    {
        return CreateClient(new Uri(app.Urls.Single()), new SocketsHttpHandler());
    }

    private static HttpClient CreateClient(Uri address, SocketsHttpHandler handler)
    {
        return new HttpClient(handler)
        {
            BaseAddress = address,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
    }

    /// <summary>Invokes a handler and returns the types of the frames it answered with.</summary>
    private static async Task<List<MessageType>> InvokeAsync(HttpClient client, string handler, object input)
    {
        var responseEnded = new TaskCompletionSource();
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/invoke/{nameof(KestrelInvocationService)}/{handler}");
        request.Version = client.DefaultRequestVersion;
        request.VersionPolicy = client.DefaultVersionPolicy;

        // Over HTTP/1.1, HttpClient reads the response only after it has sent the whole request.
        var requestEnd = request.Version.Major == 1 ? Task.CompletedTask : responseEnded.Task;
        request.Content = new InvocationContent(input, requestEnd);

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return ReadFrameTypes(await response.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            responseEnded.TrySetResult();
        }
    }

    private static List<MessageType> ReadFrameTypes(ReadOnlySpan<byte> body)
    {
        List<MessageType> types = [];
        while (!body.IsEmpty)
        {
            var header = MessageHeader.Read(body);
            types.Add(header.Type);
            body = body[(MessageHeader.Size + (int)header.Length)..];
        }

        return types;
    }

    /// <summary>
    ///     The frames that start an invocation, then an open request until <paramref name="end" />. One
    ///     more frame follows, because Restate can have one on the way when the handler finishes. If the
    ///     stream was reset by then, sending it fails and the request never ends.
    /// </summary>
    private sealed class InvocationContent : HttpContent
    {
        private readonly Task _end;
        private readonly byte[] _start;

        public InvocationContent(object input, Task end)
        {
            _end = end;
            Headers.ContentType = new MediaTypeHeaderValue("application/vnd.restate.invocation.v6");

            using var frames = new MemoryStream();
            WriteFrame(frames, MessageType.Start, new Gen.StartMessage
            {
                Id = ByteString.CopyFromUtf8("inv"),
                DebugId = "inv",
                KnownEntries = 1
            });
            WriteFrame(frames, MessageType.InputCommand, new Gen.InputCommandMessage
            {
                Value = new Gen.Value { Content = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(input)) }
            });
            _start = frames.ToArray();
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_start);
            await stream.FlushAsync();
            await _end;
            await Task.Delay(10); // The way from the endpoint to Restate and back.

            // A synchronous write to the stream would block a thread, and there are only as many as processors.
            using var frame = new MemoryStream();
            WriteFrame(frame, MessageType.SignalNotification, new Gen.SignalNotificationMessage
            {
                Idx = 17,
                Void = new Gen.Void()
            });
            await stream.WriteAsync(frame.ToArray());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private static void WriteFrame(Stream stream, MessageType type, IMessage message)
        {
            Span<byte> header = stackalloc byte[MessageHeader.Size];
            MessageHeader.Create(type, MessageFlags.None, (uint)message.CalculateSize()).Write(header);
            stream.Write(header);
            message.WriteTo(stream);
        }
    }
}
