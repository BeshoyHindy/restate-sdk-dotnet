using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Endpoint;

[Service]
public class KestrelInvocationService
{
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
///     Drives <c>MapRestate()</c> on a real Kestrel over HTTP/2, the way Restate does: the request stays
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

    private static async Task<WebApplication> StartAsync(Action<KestrelServerLimits> configureLimits)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
            configureLimits(options.Limits);
        });
        builder.Services.AddRestate(options => options.AddService<KestrelInvocationService>());

        var app = builder.Build();
        app.MapRestate();
        app.MapPost("/other", (HttpRequest request) => request.Body.CopyToAsync(Stream.Null));
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app)
    {
        return new HttpClient
        {
            BaseAddress = new Uri(app.Urls.Single()),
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
        request.Content = new InvocationContent(input, responseEnded.Task);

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

    /// <summary>The frames that start an invocation, then an open request until <paramref name="end" />.</summary>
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
