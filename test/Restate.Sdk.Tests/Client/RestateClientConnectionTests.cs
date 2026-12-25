using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Restate.Sdk.Client;

namespace Restate.Sdk.Tests.Client;

/// <summary>Drives the client over real connections, for what <see cref="HttpClient" /> itself does.</summary>
public class RestateClientConnectionTests
{
    public static TheoryData<string> RequestsWithoutABody => ["call", "call-typeinfo", "send", "cancel"];

    [Theory]
    [MemberData(nameof(RequestsWithoutABody))]
    public async Task ClosedConnection_DoesNotRepeatTheRequest(string operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var server = new ClosingServer();
        using var client = new RestateClient(server.Address, new RestateClientOptions { AdminAddress = server.Address });
        var service = client.Service("Greeter");

        await Assert.ThrowsAsync<HttpRequestException>(() => operation switch
        {
            "call" => service.Call<string>("Greet", ct: ct),
            "call-typeinfo" => service.Call("Greet", ClientTestJsonContext.Default.String, ct),
            "send" => service.Send("Greet", ct: ct),
            _ => client.Cancel("inv-1", ct)
        });

        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void ClientFromAnAddress_HasNoTimeLimit()
    {
        var address = new Uri("http://localhost:8080");
        using var plain = new RestateClient(address);
        using var configured = new RestateClient(address, new RestateClientOptions());

        Assert.Equal(Timeout.InfiniteTimeSpan, Http(plain).Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, Http(configured).Timeout);
    }

    [Fact]
    public void ClientFromAnHttpClient_KeepsItsTimeLimit()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
        using var client = new RestateClient(http);

        Assert.Equal(TimeSpan.FromSeconds(7), Http(client).Timeout);
    }

    [Fact]
    public void ClientFromAnAddress_RenewsItsConnectionsAndOpensThemItself()
    {
        var address = new Uri("http://localhost:8080");
        using var plain = new RestateClient(address);
        using var configured = new RestateClient(address, new RestateClientOptions());

        foreach (var client in new[] { plain, configured })
        {
            var handler = Assert.IsType<SocketsHttpHandler>(Handler(Http(client)));
            Assert.Equal(TimeSpan.FromMinutes(2), handler.PooledConnectionLifetime);
            // Connections_UseTcpKeepAlive shows what this callback does to a connection.
            Assert.NotNull(handler.ConnectCallback);
        }
    }

    [Fact]
    public async Task Connections_UseTcpKeepAlive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = new ClosingServer();
        using var handler = IngressHttpClient.CreateHandler();
        var options = new List<int>();
        handler.PlaintextStreamFilter = (context, _) =>
        {
            options.AddRange(KeepAliveOptions(((NetworkStream)context.PlaintextStream).Socket));
            return ValueTask.FromResult(context.PlaintextStream);
        };
        using var http = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => http.PostAsync(server.Address, new StringContent(""),
            timeout.Token));

        Assert.NotEqual(0, options[0]);
        Assert.Equal([30, 10, 3], options[1..]);
    }

    [Fact]
    public void KeepAlive_WhenTheSystemRefusesAnOption_IsStillOn()
    {
        // A Unix domain socket takes SO_KEEPALIVE and refuses the three TCP options.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        IngressHttpClient.EnableKeepAlive(socket);

        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Throws<SocketException>(
            () => socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30));
    }

    /// <summary>Keep-alive on or off, then the idle time, the interval (both in seconds) and the tries.</summary>
    private static int[] KeepAliveOptions(Socket socket)
    {
        return
        [
            (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!,
            (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!,
            (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!,
            (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount)!
        ];
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_http")]
    private static extern ref HttpClient Http(RestateClient client);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handler")]
    private static extern ref HttpMessageHandler Handler(HttpMessageInvoker client);

    /// <summary>Reads the headers of each request, counts it and closes the connection without an answer.</summary>
    private sealed class ClosingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _loop;
        private int _requests;

        public ClosingServer()
        {
            _listener.Start();
            Address = new Uri($"http://{_listener.LocalEndpoint}");
            _loop = AcceptAsync();
        }

        public Uri Address { get; }

        public int Requests => Volatile.Read(ref _requests);

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _loop;
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException)
                {
                    return;
                }

                using (connection)
                {
                    using var reader = new StreamReader(connection.GetStream());
                    string? line;
                    do
                        line = await reader.ReadLineAsync();
                    while (line is { Length: > 0 });

                    if (line is not null)
                        Interlocked.Increment(ref _requests);
                }
            }
        }
    }
}
