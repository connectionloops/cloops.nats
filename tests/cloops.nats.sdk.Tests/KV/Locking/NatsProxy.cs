using System.Net;
using System.Net.Sockets;

namespace cloops.nats.sdk.Tests;

/// <summary>A TCP proxy in front of NATS that can go down, or swallow replies, on demand.</summary>
internal sealed class NatsProxy : IDisposable
{
    private readonly Uri _target;
    private readonly List<TcpClient> _connections = [];
    private readonly int _port;
    private TcpListener _listener;
    private volatile bool _dropReplies;

    public NatsProxy(string target)
    {
        _target = new Uri(target);
        _listener = Listen(0);
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public string Url => $"nats://127.0.0.1:{_port}";

    /// <summary>Requests still reach the server, but nothing comes back.</summary>
    public void DropReplies() => _dropReplies = true;

    /// <summary>Closes every connection and refuses new ones.</summary>
    public void Stop()
    {
        _listener.Stop();
        lock (_connections)
        {
            _connections.ForEach(c => c.Dispose());
            _connections.Clear();
        }
    }

    public void Start()
    {
        _dropReplies = false;
        _listener = Listen(_port);
    }

    public void Dispose() => Stop();

    private TcpListener Listen(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        _ = AcceptAsync(listener);
        return listener;
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                var server = new TcpClient();
                lock (_connections) _connections.AddRange([client, server]);
                await server.ConnectAsync(_target.Host, _target.Port);
                _ = PumpAsync(client, server, isReply: false);
                _ = PumpAsync(server, client, isReply: true);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // stopped
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, bool isReply)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            int read;
            while ((read = await from.GetStream().ReadAsync(buffer)) > 0)
            {
                if (isReply && _dropReplies) continue;
                await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // disconnected
        }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }
}
