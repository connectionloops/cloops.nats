using System.Runtime.CompilerServices;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace CLOOPS.NATS;

/// <summary>
/// Lists, replays and deletes the dead letters on one <c>DeadLetter</c> subject.
/// </summary>
/// <param name="client">The NATS client.</param>
/// <param name="subject">The <c>DeadLetter</c> subject of the consumers.</param>
/// <remarks>
/// A replay goes to <c>replay.&lt;stream&gt;.&lt;consumer&gt;.&lt;id&gt;</c> on the original stream, so only the
/// consumer that failed receives it. The stream must capture <c>replay.&lt;stream&gt;.&gt;</c> and the consumer's
/// filter must include <c>replay.&lt;stream&gt;.&lt;consumer&gt;.*</c>.
/// </remarks>
public sealed class NatsDeadLetterQueue(ICloopsNatsClient client, string subject)
{
    /// <summary>
    /// Reads the dead letters, oldest first, without removing them. Those stored after the call started are
    /// left out, so replaying while listing ends. Other messages on the subject are skipped.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async IAsyncEnumerable<NatsDeadLetter> ListAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var stream = await GetStreamAsync(ct).ConfigureAwait(false);
        var last = (await FindAsync(stream, new() { LastBySubj = subject }, ct).ConfigureAwait(false))?.Seq ?? 0;
        for (var next = 1UL; next <= last; next++)
        {
            var msg = await FindAsync(stream, new() { NextBySubj = subject, Seq = next }, ct).ConfigureAwait(false);
            if (msg is null || msg.Seq > last)
                yield break;

            next = msg.Seq;
            if (NatsDeadLetter.From(msg, client.Connection.HeaderParser) is { } letter)
                yield return letter;
        }
    }

    /// <summary>Reads one dead letter, or returns <c>null</c> when it is not on this subject (any more).</summary>
    /// <param name="sequence">The dead letter's <see cref="NatsDeadLetter.Sequence"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<NatsDeadLetter?> GetAsync(ulong sequence, CancellationToken ct = default)
        => await GetAsync(await GetStreamAsync(ct).ConfigureAwait(false), sequence, ct).ConfigureAwait(false);

    /// <summary>
    /// Sends one dead letter back to the consumer that failed, and removes it once the replay is stored.
    /// </summary>
    /// <param name="sequence">The dead letter's <see cref="NatsDeadLetter.Sequence"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False when it is not on this subject (any more), for example because it was already replayed.</returns>
    /// <exception cref="InvalidOperationException">The stream or consumer is not set up for replays. Nothing was sent.</exception>
    public async Task<bool> ReplayAsync(ulong sequence, CancellationToken ct = default)
    {
        var stream = await GetStreamAsync(ct).ConfigureAwait(false);
        if (await GetAsync(stream, sequence, ct).ConfigureAwait(false) is not { } letter)
            return false;

        await ReplayAsync(stream, letter, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Replays every dead letter present when the call started, oldest first. Stops at the first error;
    /// what was not replayed stays.
    /// </summary>
    /// <param name="where">Chooses what to replay, for example one consumer. Null replays everything.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were replayed.</returns>
    public async Task<int> ReplayAllAsync(Func<NatsDeadLetter, bool>? where = null, CancellationToken ct = default)
    {
        var stream = await GetStreamAsync(ct).ConfigureAwait(false);
        var replayed = 0;
        await foreach (var letter in ListAsync(ct).ConfigureAwait(false))
        {
            if (where is not null && !where(letter))
                continue;

            await ReplayAsync(stream, letter, ct).ConfigureAwait(false);
            replayed++;
        }

        return replayed;
    }

    /// <summary>Removes one dead letter without replaying it.</summary>
    /// <param name="sequence">The dead letter's <see cref="NatsDeadLetter.Sequence"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False when it is not on this subject (any more).</returns>
    public async Task<bool> DeleteAsync(ulong sequence, CancellationToken ct = default)
    {
        var stream = await GetStreamAsync(ct).ConfigureAwait(false);
        return await GetAsync(stream, sequence, ct).ConfigureAwait(false) is not null
            && await DeleteAsync(stream, sequence, ct).ConfigureAwait(false);
    }

    private async Task ReplayAsync(INatsJSStream stream, NatsDeadLetter letter, CancellationToken ct)
    {
        var target = NatsDeadLetterHeaders.ReplaySubject(letter);
        var source = await client.JsContext.GetStreamAsync(letter.Stream, cancellationToken: ct).ConfigureAwait(false);
        var consumer = await client.JsContext.GetConsumerAsync(letter.Stream, letter.Consumer, ct).ConfigureAwait(false);

        // Stored but never delivered would be a loss, so check before sending.
        var filters = consumer.Info.Config.FilterSubjects ?? [];
        if (consumer.Info.Config.FilterSubject is { Length: > 0 } filter)
            filters = [.. filters, filter];
        if (filters.Count > 0 && new NatsSubjectMatcher(filters).Match(target) is null)
            throw new InvalidOperationException(NotSetUp($"add {NatsDeadLetterHeaders.ReplayPrefix(letter.Stream, letter.Consumer)}* to the filter subjects of consumer {letter.Consumer}"));
        if (source.Info.Config.SubjectTransform is { } transform && (string.IsNullOrEmpty(transform.Src) || new NatsSubjectMatcher([transform.Src]).Match(target) is not null))
            throw new InvalidOperationException(NotSetUp($"exclude it from the subject transform of stream {letter.Stream}"));

        try
        {
            // The id makes a second replay of the same dead letter harmless, should the delete below not happen.
            var ack = await client.JsContext.PublishAsync(
                target,
                letter.Data,
                NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                new NatsJSPubOpts
                {
                    MsgId = $"replay:{stream.Info.Config.Name}:{letter.Sequence}:{letter.StoredAt.UtcTicks}",
                    ExpectedStream = letter.Stream,
                },
                NatsDeadLetterHeaders.ForReplay(letter),
                ct).ConfigureAwait(false);
            EnsureStored(ack);
        }
        catch (NatsJSPublishNoResponseException ex)
        {
            throw new InvalidOperationException(NotSetUp($"add replay.{letter.Stream}.> to the subjects of stream {letter.Stream} and allow this client to publish on it, unless the server is unreachable"), ex);
        }

        await DeleteAsync(stream, letter.Sequence, ct).ConfigureAwait(false);

        string NotSetUp(string fix) => $"Dead letter {letter.Sequence} was not replayed: subject {target} does not reach the consumer. To enable replays, {fix}.";
    }

    /// <summary>
    /// Throws unless a stream stored the message. A duplicate counts: the first copy was stored.
    /// </summary>
    internal static void EnsureStored(PubAckResponse ack)
    {
        if (ack.Error is { } error)
            throw new NatsJSApiException(error);
        if (string.IsNullOrEmpty(ack.Stream))
            throw new NatsJSException("The reply did not come from a stream; something else answers on this subject.");
    }

    private async Task<INatsJSStream> GetStreamAsync(CancellationToken ct)
    {
        var name = await NatsSubscriptionProcessor.GetMatchingFirstStreamNameAsync(client.JsContext, subject, ct).ConfigureAwait(false);
        return await client.JsContext.GetStreamAsync(name, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<NatsDeadLetter?> GetAsync(INatsJSStream stream, ulong sequence, CancellationToken ct)
        => await FindAsync(stream, new() { Seq = sequence }, ct).ConfigureAwait(false) is { } msg && msg.Subject == subject
            ? NatsDeadLetter.From(msg, client.Connection.HeaderParser)
            : null;

    private static async Task<StoredMessage?> FindAsync(INatsJSStream stream, StreamMsgGetRequest request, CancellationToken ct)
    {
        try
        {
            return (await stream.GetAsync(request, ct).ConfigureAwait(false)).Message;
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 404)
        {
            return null;
        }
    }

    private static async Task<bool> DeleteAsync(INatsJSStream stream, ulong sequence, CancellationToken ct)
    {
        try
        {
            return (await stream.DeleteMessageAsync(new StreamMsgDeleteRequest { Seq = sequence }, ct).ConfigureAwait(false)).Success;
        }
        catch (NatsJSApiException)
        {
            // Someone else may have removed it first. The error code does not say so.
            if (await FindAsync(stream, new() { Seq = sequence }, ct).ConfigureAwait(false) is not null)
                throw;
            return false;
        }
    }
}
