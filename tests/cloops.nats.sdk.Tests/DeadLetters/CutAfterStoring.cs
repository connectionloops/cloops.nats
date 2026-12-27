using System.Diagnostics.Metrics;
using CLOOPS.NATS;
using cloops.nats.sdk.Tests.Consumer;

namespace cloops.nats.sdk.Tests.DeadLetters;

/// <summary>Cuts the connection in the moment between the dead letter and the terminate, once.</summary>
internal sealed class CutAfterStoring(TcpProxy proxy) : INatsMetricsService
{
    private readonly NatsMetricsService inner = new();
    private int stored;

    public int Stored => Volatile.Read(ref stored);

    public Histogram<double> natsSubMsgProcessMs => inner.natsSubMsgProcessMs;

    public void RecordNatsSubMsgProcessMs(double duration, string fn, string status, bool retryable) { }

    public void RecordDeadLetters(string consumer, string fn, int count)
    {
        if (count > 0 && Interlocked.Increment(ref stored) == 1)
            proxy.Cut();
    }
}
