using System.Collections.Concurrent;
using System.Text;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.DeadLetters;

public class DeadLetterReplayTests : DeadLetterTestBase
{
    private readonly ConcurrentQueue<NatsMsg<Payload>> seen = new();
    private volatile bool broken = true;

    private Task<NatsAck> Handle(NatsMsg<Payload> msg, CancellationToken ct)
    {
        seen.Enqueue(msg);
        return broken ? throw new InvalidOperationException("bug") : Task.FromResult(new NatsAck(true));
    }

    private Task HandledAsync(int count) => UntilAsync(() => Task.FromResult(seen.Count == count));

    [JetStreamFact]
    public async Task ReachesOnlyTheConsumerThatFailed()
    {
        var others = 0;
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await CreateDurableAsync("other-filtered");
        await CreateDurableAsync("other-unfiltered", filters: ">");
        StartOther(new(Subject, typeof(TestHandler), TestHandler.Method, "other-filtered"), Count);
        StartOther(new(Subject, typeof(TestHandler), TestHandler.Method, "other-unfiltered"), Count);
        await CreateDurableAsync("other-greedy", filters: $"replay.{Stream}.>");
        StartOther(new($"replay.{Stream}.>", typeof(TestHandler), TestHandler.Method, "other-greedy"), Count);
        Start(Handle, s => WithDeadLetter(s, 1));
        await PublishRawAsync("{\"value\":7}", new NatsHeaders { ["Tenant"] = "a" }, id: "order-7");
        var letter = await SingleLetterAsync();
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref others) == 2));

        broken = false;
        Assert.True(await Queue.ReplayAsync(letter.Sequence));
        await HandledAsync(2);
        await SettledAsync();

        // These two received the replay as well, and acked it without running their handlers.
        foreach (var other in new[] { "other-unfiltered", "other-greedy" })
            await UntilAsync(async () => (await Client.JsContext.GetConsumerAsync(Stream, other)).Info.AckFloor.StreamSeq == 2);
        Assert.Equal(2, others);
        Assert.Empty(await LettersAsync());

        var (first, replayed) = (seen.First(), seen.Last());
        Assert.Equal((first.Subject, first.Data), (replayed.Subject, replayed.Data));
        Assert.Equal(("a", "order-7"), (replayed.Headers!["Tenant"].ToString(), replayed.Headers["Nats-Msg-Id"].ToString()));
        Assert.Equal(("order-7", "order-7"), (first.GetStableId(), replayed.GetStableId()));

        NatsAck Count()
        {
            Interlocked.Increment(ref others);
            return new NatsAck(true);
        }
    }

    [JetStreamFact]
    public async Task Twice_IsHandledOnce()
    {
        await CreateStreamsAsync(StreamConfigRetention.Workqueue);
        await CreateDurableAsync();
        Start(Handle, s => WithDeadLetter(s, 1));
        await PublishAsync();
        var letter = await SingleLetterAsync();

        broken = false;
        await Task.WhenAll(Queue.ReplayAsync(letter.Sequence), Queue.ReplayAsync(letter.Sequence));
        Assert.False(await Queue.ReplayAsync(letter.Sequence));

        await SettledAsync();
        Assert.Equal(2, seen.Count);
        Assert.StartsWith($"{Stream}:1:", seen.First().GetStableId());
        Assert.Equal(seen.First().GetStableId(), seen.Last().GetStableId());
    }

    [JetStreamFact]
    public async Task ThatFailsAgain_ReturnsToTheQueueOnce_WithItsOrigin()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        Start(Handle, s => WithDeadLetter(s, 2));
        await PublishRawAsync("{\"value\":7}", id: "order-7");
        await PublishAsync();
        await UntilAsync(async () => (await LettersAsync()).Count == 2);

        Assert.Equal(2, await Queue.ReplayAllAsync());
        await UntilAsync(async () => (await LettersAsync()).Count == 2);
        Assert.Equal(1, await Queue.ReplayAllAsync(letter => letter.StreamSequence == 1));
        await UntilAsync(async () => (await LettersAsync()).Any(letter => letter.Replays == 2));

        var again = (await LettersAsync()).Single(letter => letter.StreamSequence == 1);
        Assert.Equal((Subject, Stream, ConsumerId), (again.Subject, again.Stream, again.Consumer));
        Assert.Equal((2UL, 2), (again.Attempts, again.Replays));
        Assert.Equal("order-7", again.Headers["Nats-Msg-Id"].ToString());
        Assert.Equal("{\"value\":7}", Encoding.UTF8.GetString(again.Data.Span));
        Assert.Equal(2 * 2 + 2 * 2 + 2, seen.Count);
    }

    [JetStreamTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutTheSetup_IsRefusedAndKeepsTheDeadLetter(bool filtered)
    {
        await Client.JsContext.CreateStreamAsync(new StreamConfig(Stream, [Subject]));
        await CreateDeadLetterStreamAsync();
        await CreateDurableAsync(filters: filtered ? Subject : ">");
        Start(Handle, s => WithDeadLetter(s, 1));
        await PublishAsync();
        var letter = await SingleLetterAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Queue.ReplayAsync(letter.Sequence));

        Assert.Contains($"replay.{Stream}.{ConsumerId}", error.Message);
        Assert.Contains(filtered ? "filter subjects of consumer" : "subjects of stream", error.Message);
        Assert.Single(await LettersAsync());
    }

    [JetStreamTheory]
    [InlineData(StreamConfigRetention.Limits)]
    [InlineData(StreamConfigRetention.Workqueue)]
    public async Task DoNotReplaceEachOther_InAStreamThatKeepsOnePerSubject(StreamConfigRetention retention)
    {
        await CreateStreamsAsync(retention, perSubject: 1);
        await CreateDurableAsync();
        Start(Handle, s => WithDeadLetter(s, 1));
        await PublishAsync();
        var letter = await SingleLetterAsync();
        await SettledAsync();
        await StopAsync();

        // A source stream that was recreated yields the same origin again.
        (await Client.JsContext.PublishAsync(DeadLetter, letter.Data, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, headers: Copy(letter.Stored))).EnsureSuccess();
        Assert.Equal(2, await Queue.ReplayAllAsync());

        Assert.Equal(2UL, (ulong)(await InfoAsync()).NumPending);
        var handled = 0;
        StartOther(WithDeadLetter(Subject), () => new NatsAck(Interlocked.Increment(ref handled) > 0));
        await SettledAsync();
        Assert.Equal(2, handled);

        static NatsHeaders Copy(NatsHeaders headers) => new(headers.Where(h => h.Key != "Nats-Msg-Id").ToDictionary());
    }

    [JetStreamFact]
    public async Task ThatTheStreamWouldRename_IsRefused()
    {
        await Client.JsContext.CreateStreamAsync(new StreamConfig(Stream, [Subject, $"replay.{Stream}.>"]) { SubjectTransform = new() { Src = "replay.>", Dest = "tenant.replay.>" } });
        await CreateDeadLetterStreamAsync();
        await CreateDurableAsync();
        Start(Handle, s => WithDeadLetter(s, 1));
        await PublishAsync();
        var letter = await SingleLetterAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Queue.ReplayAsync(letter.Sequence));

        Assert.Contains("subject transform", error.Message);
        Assert.Single(await LettersAsync());
    }

    [JetStreamFact]
    public async Task Queue_ReadsAndDeletesOnlyItsOwnDeadLetters()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        Start(Handle, s => WithDeadLetter(s, 1));
        await PublishAsync();
        var letter = await SingleLetterAsync();
        await Client.JsContext.PublishAsync(DeadLetter, "not a dead letter");
        await Client.JsContext.UpdateStreamAsync(new StreamConfig(DeadLetterStream, [DeadLetter, DeadLetter + ".other"]));
        var other = new NatsDeadLetterQueue(Client, DeadLetter + ".other");

        Assert.False(await other.DeleteAsync(letter.Sequence));
        Assert.False(await other.ReplayAsync(letter.Sequence));
        Assert.Single(await LettersAsync());
        Assert.NotNull(await Queue.GetAsync(letter.Sequence));

        Assert.True(await Queue.DeleteAsync(letter.Sequence));
        Assert.False(await Queue.DeleteAsync(letter.Sequence));
        Assert.Empty(await LettersAsync());
    }
}
