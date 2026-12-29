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
        // A process that another test is just starting (a container command) holds copies of this process's sockets
        // for some milliseconds, so the port can still be in use after Stop.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                _ = AcceptAsync(listener);
                return listener;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && DateTime.UtcNow < deadline)
            {
                listener.Dispose();
                Thread.Sleep(10);
            }
        }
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
