using System.Text.Json;
using CLOOPS.NATS.Locking;
using Xunit;

namespace cloops.nats.sdk.Tests;

/// <summary>Clients before 2.1 share the bucket during a rolling deploy.</summary>
public class LockDocCompatibilityTests : LockTestBase
{
    private readonly record struct OldLockDoc(string owner, long expiresAtUnixMs);

    [JetStreamFact]
    public async Task OldClient_ReadsOwnerAndExpiryOfANewLock()
    {
        await using var handle = await AcquireAsync();

        var seen = (await Store.GetEntryAsync<OldLockDoc>(Key)).Value;
        Assert.Equal(Short.OwnerId, seen.owner);
        Assert.InRange(seen.expiresAtUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1, 2000);

        var stored = (await Store.GetEntryAsync<JsonElement>(Key)).Value;
        Assert.Equal(JsonValueKind.String, stored.GetProperty("expiresAtUnixMs").ValueKind);
    }

    [JetStreamFact]
    public async Task NewClient_WaitsForAnOldLock_ThenTakesItOnceExpired()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(2);
        await Store.PutAsync(Key, new OldLockDoc(Short.OwnerId, expiresAt.ToUnixTimeMilliseconds()));

        Assert.Null(await Locker().TryAcquireAsync(Key));
        await using var handle = await Locker().TryAcquireAsync(Key, TimeSpan.FromSeconds(5));

        Assert.NotNull(handle);
        Assert.True(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expiresAt.ToUnixTimeMilliseconds());
    }
}
