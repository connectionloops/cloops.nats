using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests.Outages;

/// <summary>
/// Needs Docker as well as <c>NATS_TEST_URL</c>: the test stops, restarts or reconfigures a server of its own.
/// </summary>
public sealed class OwnServerFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> HasDocker = new(() =>
    {
        try { return NatsContainer.Docker("version").Code == 0; }
        catch (Exception) { return false; }
    });

    public OwnServerFactAttribute()
    {
        Skip = new JetStreamFactAttribute().Skip ?? (HasDocker.Value ? null : "Docker is needed to run a server this test can stop.");
    }
}

/// <summary>A JetStream server on a fixed port that a test can stop, restart and put into lame duck mode.</summary>
internal sealed class NatsContainer : IAsyncDisposable
{
    /// <summary>The container CLI; <c>NATS_TEST_DOCKER</c> can name a compatible one, such as <c>podman</c>.</summary>
    private static readonly string Cli = Environment.GetEnvironmentVariable("NATS_TEST_DOCKER") is { Length: > 0 } cli ? cli : "docker";

    private readonly string name = $"cloops-nats-it-{Guid.NewGuid():N}";
    private readonly string directory = Directory.CreateTempSubdirectory("cloops-nats-it-").FullName;

    /// <summary>The shortest lame duck mode the server accepts, with a short grace period before it drops clients.</summary>
    private const string Config = """
        listen: 0.0.0.0:4222
        jetstream { store_dir: /data }
        lame_duck_duration: 30s
        lame_duck_grace_period: 4s
        """;

    public NatsContainer()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        SetConfig();
        Run("create", "--name", name, "-p", $"127.0.0.1:{Port}:4222", "nats:2.14", "-c", "/nats.conf");
        CopyConfig();
    }

    public int Port { get; }

    public string Url => $"nats://127.0.0.1:{Port}";

    /// <summary>Starts the server, on the same port and with what it had stored, and waits until it answers.</summary>
    public async Task StartAsync(string? url = null)
    {
        Run("start", name);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                await using var probe = new NatsConnection(new NatsOpts { Url = url ?? Url });
                await probe.ConnectAsync();
                return;
            }
            catch (NatsException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }
        }
    }

    public void Stop() => Run("stop", "-t", "5", name);

    /// <summary>JetStream stops at once; clients are disconnected a few seconds later and the server exits.</summary>
    public void EnterLameDuckMode() => Run("kill", "--signal", "USR2", name);

    public async Task WaitForExitAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (Run("inspect", "-f", "{{.State.Running}}", name).Trim() != "false")
        {
            Assert.True(DateTime.UtcNow < deadline, "The server did not stop.");
            await Task.Delay(200);
        }
    }

    /// <summary>Sets the only accepted password, from the next start.</summary>
    public void RequirePassword(string password)
    {
        SetConfig($"\nauthorization {{ user: app, password: {password} }}");
        CopyConfig();
    }

    public ValueTask DisposeAsync()
    {
        Docker("rm", "-f", "-v", name);
        Directory.Delete(directory, recursive: true);
        return default;
    }

    internal static (int Code, string Output) Docker(params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(Cli, args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, process.ExitCode == 0 ? output : error.Result);
    }

    private static string Run(params string[] args)
    {
        var (code, output) = Docker(args);
        return code == 0 ? output : throw new InvalidOperationException($"{Cli} {string.Join(' ', args)}: {output}");
    }

    private void SetConfig(string more = "") => File.WriteAllText(Path.Combine(directory, "nats.conf"), Config + more);

    private void CopyConfig() => Run("cp", Path.Combine(directory, "nats.conf"), $"{name}:/nats.conf");
}

/// <summary>A theory with the needs of <see cref="OwnServerFactAttribute"/>.</summary>
public sealed class OwnServerTheoryAttribute : TheoryAttribute
{
    public OwnServerTheoryAttribute() => Skip = new OwnServerFactAttribute().Skip;
}
