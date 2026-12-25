using System.Net;
using System.Net.Sockets;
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
