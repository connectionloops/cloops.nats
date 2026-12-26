using CLOOPS.NATS;
using CLOOPS.NATS.Attributes;
using CLOOPS.NATS.Meta;
using NATS.Client.JetStream;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class NatsRetryPolicyTests
{
    private static NatsConsumerAttribute Durable(int maxAttempts = 0, string backoff = "", string heartbeatFor = "")
        => new("orders.>", "orders") { MaxAttempts = maxAttempts, RetryBackoff = backoff, HeartbeatFor = heartbeatFor };

    [Fact]
    public void NothingDeclared_MeansNoPolicyAndNoHeartbeat()
    {
        Assert.Null(NatsRetryPolicy.From(Durable()));
        Assert.Equal(TimeSpan.Zero, NatsRetryPolicy.HeartbeatFrom(Durable()));
    }

    [Theory]
    [InlineData(1, 0.25)]
    [InlineData(2, 5)]
    [InlineData(3, 120)]
    [InlineData(50, 120)]
    public void Backoff_FollowsTheDeliveryCount_AndRepeatsTheLastValue(ulong attempt, double seconds)
    {
        var policy = NatsRetryPolicy.From(Durable(backoff: "250ms, 5s,2m"))!;

        Assert.Equal(TimeSpan.FromSeconds(seconds), policy.Next(null, attempt)!.Opts!.Value.NakDelay);
    }

    [Fact]
    public void Backoff_KeepsTheOtherOptionsOfTheHandlersNak()
    {
        var policy = NatsRetryPolicy.From(Durable(backoff: "1s"))!;

        var ack = policy.Next(new NatsAck(false, _opts: new AckOpts { DoubleAck = false }), 1)!;

        Assert.True(ack.ShouldRetryDelivery);
        Assert.False(ack.Opts!.Value.DoubleAck);
    }

    [Fact]
    public void MaxAttemptsAlone_ChangesOnlyTheLastAttempt()
    {
        var policy = NatsRetryPolicy.From(Durable(maxAttempts: 3))!;
        var nak = new NatsAck(false);

        Assert.Null(policy.Next(null, 2));
        Assert.Same(nak, policy.Next(nak, 2));
        Assert.False(policy.Next(null, 3)!.ShouldRetryDelivery);
        Assert.False(policy.Next(nak, 4)!.ShouldRetryDelivery);
    }

    [Theory]
    [InlineData(-1, "", "")]
    [InlineData(0, "1s,,5s", "")]
    [InlineData(0, "5", "")]
    [InlineData(0, "-5s", "")]
    [InlineData(0, "", "soon")]
    public void InvalidOptions_AreRejected(int maxAttempts, string backoff, string heartbeatFor)
    {
        var consumer = Durable(maxAttempts, backoff, heartbeatFor);

        Assert.Throws<InvalidOperationException>(() =>
        {
            NatsRetryPolicy.From(consumer);
            NatsRetryPolicy.HeartbeatFrom(consumer);
        });
    }

    [Fact]
    public void CoreSubscription_RejectsDurableOnlyOptions()
    {
        Assert.Throws<InvalidOperationException>(() => NatsRetryPolicy.From(new NatsConsumerAttribute("orders") { MaxAttempts = 3 }));
        Assert.Throws<InvalidOperationException>(() => NatsRetryPolicy.HeartbeatFrom(new NatsConsumerAttribute("orders") { HeartbeatFor = "1m" }));
    }
}
