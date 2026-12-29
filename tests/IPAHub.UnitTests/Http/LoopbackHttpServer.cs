using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IPAHub.UnitTests.Http;

/// <summary>
/// A minimal HTTP/1.1 server on 127.0.0.1 that answers each connection with bytes the test writes itself, so tests can
/// send what real clients never would (truncated bodies, corrupt encodings, odd headers). One request per connection.
/// </summary>
internal sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, string, NetworkStream, Task> _handler;
    private readonly Task _loop;

    /// <param name="handler">(method, path, stream): writes the raw response. The connection is closed afterwards.</param>
    public LoopbackHttpServer(Func<string, string, NetworkStream, Task> handler)
    {
        _handler = handler;
        _listener.Start();
        _loop = AcceptLoopAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string Url(string path) => $"http://127.0.0.1:{Port}{path}";
    public ConcurrentQueue<string> Requests { get; } = new();
    /// <summary>The full request heads, for tests about headers.</summary>
    public ConcurrentQueue<string> Heads { get; } = new();

    public static byte[] Head(int status, string reason, params string[] headers)
    {
        var sb = new StringBuilder($"HTTP/1.1 {status} {reason}\r\n");
        foreach (var h in headers) sb.Append(h).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static async Task WriteAsync(NetworkStream s, int status, string reason, byte[] body, params string[] headers)
    {
        await s.WriteAsync(Head(status, reason, [.. headers, $"Content-Length: {body.Length}"]));
        await s.WriteAsync(body);
        await s.FlushAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = await ReadHeadAsync(stream);
                var parts = head.Split(' ', 3);
                var method = parts[0];
                var path = parts.Length > 1 ? parts[1] : "/";
                Heads.Enqueue(head);
                Requests.Enqueue($"{method} {path}");
                await _handler(method, path, stream);
                await stream.FlushAsync();
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The client went away (e.g. it timed out); nothing to do.
            }
        }
    }

    private async Task<string> ReadHeadAsync(NetworkStream stream)
    {
        var buffer = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, _stop.Token);
            if (n == 0) break;
            buffer.Add(one[0]);
            var c = buffer.Count;
            if (c >= 4 && buffer[c - 4] == '\r' && buffer[c - 3] == '\n' && buffer[c - 2] == '\r' && buffer[c - 1] == '\n') break;
        }

        return Encoding.ASCII.GetString(buffer.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _loop; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
