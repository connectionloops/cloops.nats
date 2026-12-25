using CLOOPS.NATS;
using CLOOPS.NATS.Locking;
using NATS.Client.KeyValueStore;
using Xunit;

namespace cloops.nats.sdk.Tests;

/// <summary>Gives each test its own bucket on the server at <c>NATS_TEST_URL</c>.</summary>
public abstract class LockTestBase : IAsyncLifetime
{
    protected const string Key = "it.lock";

    internal static readonly KvDistributedLockOptions Short = new()
    {
        LeaseDuration = TimeSpan.FromSeconds(2),
        RenewInterval = TimeSpan.FromMilliseconds(400),
    };

    private CloopsNatsClient _client = null!;

    protected static string Url => Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!;

    protected string Bucket { get; } = $"locks_{Guid.NewGuid():N}";

    protected INatsKVStore Store { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Url)) return; // every test is skipped

        _client = Connect(Url);
        Store = await _client.KvContext.CreateStoreAsync(Bucket);
    }

    public async Task DisposeAsync()
    {
        if (_client is null) return;

        try { await _client.KvContext.DeleteStoreAsync(Bucket); }
        finally { await _client.DisposeAsync(); }
    }

    protected static CloopsNatsClient Connect(string url) => new(url, "lock-tests", creds: null, new CloopsNatsClientOptions
    {
        RequestTimeout = TimeSpan.FromSeconds(1),
        CommandTimeout = TimeSpan.FromSeconds(1),
        Configure = opts => opts with
        {
            ReconnectWaitMin = TimeSpan.FromMilliseconds(50),
            ReconnectWaitMax = TimeSpan.FromMilliseconds(100),
            ReconnectJitter = TimeSpan.FromMilliseconds(10),
        },
    });

    internal KvDistributedLock Locker(KvDistributedLockOptions? options = null) => new(Store, options ?? Short);

    internal async Task<DistributedLockHandle> AcquireAsync(KvDistributedLockOptions? options = null, CancellationToken ct = default) =>
        Assert.IsType<DistributedLockHandle>(await Locker(options).TryAcquireAsync(Key, ct: ct));

    protected async Task AssertReleasedAsync()
    {
        var entry = await Store.TryGetEntryAsync<LockDoc>(Key);
        Assert.IsType<NatsKVKeyDeletedException>(entry.Error);
    }

    protected static async Task<bool> IsLostWithinAsync(DistributedLockHandle handle, TimeSpan limit)
    {
        await Task.Delay(limit, handle.LockLost).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return handle.LockLost.IsCancellationRequested;
    }
}
