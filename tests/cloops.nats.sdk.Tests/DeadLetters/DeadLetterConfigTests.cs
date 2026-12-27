using CLOOPS.NATS;
using CLOOPS.NATS.Attributes;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests.DeadLetters;

public class DeadLetterConfigTests
{
    [Fact]
    public void CoreConsumer_IsRejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() => NatsRetryPolicy.DeadLetterFrom(new("orders.created") { DeadLetter = "dlq.billing" }));
        Assert.Contains("DeadLetter need a durable consumer id", error.Message);
    }

    [Theory]
    [InlineData("dlq.*")]
    [InlineData("dlq.>")]
    [InlineData("dlq billing")]
    [InlineData("orders.dead")]
    public void UnusableSubject_IsRejected(string deadLetter)
        => Assert.Throws<InvalidOperationException>(() => NatsRetryPolicy.DeadLetterFrom(new("orders.*", "billing") { DeadLetter = deadLetter }));

    [Fact]
    public void Unset_MeansNone()
    {
        Assert.Null(NatsRetryPolicy.DeadLetterFrom(new NatsConsumerAttribute("orders.created")));
        Assert.Equal("dlq.billing", NatsRetryPolicy.DeadLetterFrom(new("orders.created", "billing") { DeadLetter = "dlq.billing" }));
    }

    [Theory]
    [InlineData("$JS.ACK.ORDERS.billing.1.42.7.1700000000123456789.0", null, "ORDERS:42:1700000000123")]
    [InlineData("$JS.ACK.hub.ACCHASH.ORDERS.billing.1.42.7.1700000000000000000.0.token", null, "ORDERS:42:1700000000000")]
    [InlineData("$JS.ACK.ORDERS.billing.1.42.7.1700000000000000000.0", "order-7", "order-7")]
    [InlineData("_INBOX.abc", null, null)]
    [InlineData(null, null, null)]
    public void StableId(string? replyTo, string? msgId, string? expected)
    {
        var headers = msgId is null ? null : new NatsHeaders { ["Nats-Msg-Id"] = msgId };
        Assert.Equal(expected, new NatsMsg<string>("orders.created", replyTo, 0, headers, "", null).GetStableId());
    }
}
