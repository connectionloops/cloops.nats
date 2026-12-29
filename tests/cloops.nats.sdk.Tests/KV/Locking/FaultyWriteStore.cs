using System.Reflection;
using CLOOPS.NATS.Locking;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace cloops.nats.sdk.Tests;

public enum WriteFault { LostRequest, LostReply, LateRequest }

/// <summary>A KV store whose lock writes never answer; <see cref="WriteFault"/> says what reaches the server.</summary>
public class FaultyWriteStore : DispatchProxy
{
    private INatsKVStore _inner = null!;
    private WriteFault _fault;
    private int _faults;

    /// <param name="inner">The real store.</param>
    /// <param name="fault">What happens to a faulty write.</param>
    /// <param name="faults">How many writes fail; later ones work.</param>
    public static INatsKVStore Wrap(INatsKVStore inner, WriteFault fault, int faults = int.MaxValue)
    {
        var proxy = Create<INatsKVStore, FaultyWriteStore>();
        ((FaultyWriteStore)(object)proxy)._inner = inner;
        ((FaultyWriteStore)(object)proxy)._fault = fault;
        ((FaultyWriteStore)(object)proxy)._faults = faults;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method!.Name == nameof(INatsKVStore.TryUpdateAsync) && _faults-- > 0
            ? new ValueTask<NatsResult<ulong>>(WriteAsync((string)args![0]!, (LockDoc)args[1]!, (ulong)args[2]!, args.OfType<CancellationToken>().Single()))
            : method.Invoke(_inner, args);

    private async Task<NatsResult<ulong>> WriteAsync(string key, LockDoc doc, ulong revision, CancellationToken ct)
    {
        if (_fault == WriteFault.LostReply) await _inner.TryUpdateAsync(key, doc, revision);
        if (_fault == WriteFault.LateRequest) _ = WriteLateAsync(key, doc, revision);
        await Task.Delay(Timeout.Infinite, ct);
        return default;
    }

    private async Task WriteLateAsync(string key, LockDoc doc, ulong revision)
    {
        await Task.Delay(1300);
        await _inner.TryUpdateAsync(key, doc, revision);
    }
}
