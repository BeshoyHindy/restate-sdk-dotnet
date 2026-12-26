using System.Net.Sockets;

namespace Restate.Sdk.Client;

/// <summary>Creates the <see cref="HttpClient" /> of a <see cref="RestateClient" /> that was given an address.</summary>
internal static class IngressHttpClient
{
    /// <summary>
    ///     Creates a client without a time limit. A call waits until the invocation ends, which can
    ///     take days, and the caller's token limits the wait.
    /// </summary>
    public static HttpClient Create(Uri baseUrl)
    {
        return new HttpClient(CreateHandler()) { BaseAddress = baseUrl, Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    ///     Creates a handler that renews its connections, to follow a DNS change, and that notices
    ///     when the server of a waiting call is gone. A call in progress keeps its connection.
    ///     A host that does not answer fails after <paramref name="connectTimeoutMs" />, with the same
    ///     exception as one that refuses. <see cref="SocketsHttpHandler.ConnectTimeout" /> would throw a
    ///     <see cref="TaskCanceledException" />, which callers take for their own token.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler(int connectTimeoutMs = 10_000)
    {
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                using var timeout = new CancellationTokenSource(connectTimeoutMs);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    EnableKeepAlive(socket);
                    await socket.ConnectAsync(context.DnsEndPoint, either.Token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    socket.Dispose();
                    throw new SocketException((int)SocketError.TimedOut);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    /// <summary>
    ///     Turns on TCP keep-alive: the first probe after 30 idle seconds, then every 10 seconds, and
    ///     the connection fails after 3 probes without an answer. Where the operating system refuses
    ///     one of these values, its own value stays.
    /// </summary>
    internal static void EnableKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        TrySet(SocketOptionName.TcpKeepAliveTime, 30);
        TrySet(SocketOptionName.TcpKeepAliveInterval, 10);
        TrySet(SocketOptionName.TcpKeepAliveRetryCount, 3);

        void TrySet(SocketOptionName option, int value)
        {
            try
            {
                socket.SetSocketOption(SocketOptionLevel.Tcp, option, value);
            }
            catch (SocketException)
            {
                // Without this option the connection still works, with the system's own value.
            }
        }
    }
}
