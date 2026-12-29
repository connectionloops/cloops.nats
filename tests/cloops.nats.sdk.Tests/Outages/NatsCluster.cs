using System.Net;
using System.Net.Sockets;
using CLOOPS.NATS;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace cloops.nats.sdk.Tests.Outages;

/// <summary>Three JetStream servers in one cluster, whose members a test can pause.</summary>
internal sealed class NatsCluster : IAsyncDisposable
{
    private readonly string id = $"cloops-nats-it-{Guid.NewGuid():N}";
    private readonly int[] ports = [.. Enumerable.Range(0, 3).Select(_ => FreePort())];

    public string Url(int node) => $"nats://127.0.0.1:{ports[node - 1]}";

    public async Task StartAsync()
    {
        Run("network", "create", id);
        var routes = string.Join(',', Enumerable.Range(1, 3).Select(node => $"nats://{Name(node)}:6222"));
        for (var node = 1; node <= 3; node++)
            Run("run", "-d", "--name", Name(node), "--network", id, "-p", $"127.0.0.1:{ports[node - 1]}:4222", NatsContainer.Image,
                "-js", "-n", $"n{node}", "--cluster_name", "C", "--cluster", "nats://0.0.0.0:6222", "--routes", routes);
        await Task.Delay(1000);
    }

    /// <summary>Creates a stream with three copies, once the servers have elected a leader.</summary>
    public async Task<INatsJSStream> CreateStreamAsync(ICloopsNatsClient client, string name, string subject)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            try
            {
                var stream = await client.JsContext.CreateOrUpdateStreamAsync(new StreamConfig(name, [subject]) { NumReplicas = 3 });
                await Task.Delay(1000);
                await stream.RefreshAsync();
                if (stream.Info.Cluster?.Leader is { Length: > 0 } && stream.Info.Cluster.Replicas?.All(replica => replica.Current) == true)
                    return stream;
            }
            catch (NatsException) when (DateTime.UtcNow < deadline)
            {
            }

            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("The cluster did not become ready.");
            await Task.Delay(500);
        }
    }

    public void PauseFollowers(int leader)
    {
        for (var node = 1; node <= 3; node++)
        {
            if (node != leader)
                Run("pause", Name(node));
        }
    }

    public void Resume()
    {
        for (var node = 1; node <= 3; node++)
            NatsContainer.Docker("unpause", Name(node)); // fails for the one that was not paused
    }

    public ValueTask DisposeAsync()
    {
        Resume();
        for (var node = 1; node <= 3; node++)
            NatsContainer.Docker("rm", "-f", "-v", Name(node));
        NatsContainer.Docker("network", "rm", id);
        return default;
    }

    private string Name(int node) => $"{id}-{node}";

    private static void Run(params string[] args)
    {
        var (code, _, error) = NatsContainer.Docker(args);
        if (code != 0)
            throw new InvalidOperationException($"{string.Join(' ', args)}: {error}");
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
