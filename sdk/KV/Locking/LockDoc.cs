namespace CLOOPS.NATS.Locking;

/// <summary>
/// The stored lock. <c>leaseId</c> is unique per acquisition, because <c>owner</c> may be shared by several
/// handles in one process. Clients before 2.1 ignore it and never write it, so both versions can share a bucket.
/// </summary>
internal readonly record struct LockDoc(string owner, long expiresAtUnixMs, string? leaseId = null);
