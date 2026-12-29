using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace CLOOPS.NATS;

/// <summary>
/// A JetStream context whose <c>PublishAsync</c> tries again, see <see cref="CloopsNatsClientOptions.MaxRetryAttempts"/>.
/// Without retries, and for <c>TryPublishAsync</c> and <c>PublishConcurrentAsync</c>, it does what NATS.Net does.
/// A payload that is an <see cref="IMemoryOwner{T}"/> is sent only once in any case: writing it returns its memory to
/// the pool, so a second attempt would send whatever is there by then. NATS.Net itself would, with <c>RetryAttempts</c>.
/// </summary>
internal sealed class RetryingJetStreamContext(INatsConnection connection, NatsJSOpts opts, int maxRetryAttempts, TimeSpan? window = null)
    : NatsJSContext(connection, opts), INatsJSContext
{
    private const int DuplicateInProcess = 10158;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// No retry is sent later than this after the call started. The stream recognises a copy for 2 minutes by default.
    /// </summary>
    private readonly TimeSpan retryWindow = window ?? TimeSpan.FromSeconds(90);

    // Implements the interface member again; callers only ever see the interface.
    async ValueTask<PubAckResponse> INatsJSContext.PublishAsync<T>(
        string subject,
        T? data,
        INatsSerialize<T>? serializer,
        NatsJSPubOpts? opts,
        NatsHeaders? headers,
        CancellationToken cancellationToken)
        where T : default
    {
        if (maxRetryAttempts == 0 || data is IMemoryOwner<byte>)
            return await PublishAsync(subject, data, serializer, SendOnceIfPooled(data, opts), headers, cancellationToken).ConfigureAwait(false);

        opts ??= NatsJSPubOpts.Default;
        headers = WithPublishHeaders(opts, headers);
        var hasId = headers is not null && headers.Any(header => header.Key == NatsDeadLetterHeaders.MsgId && !string.IsNullOrEmpty(header.Value.ToString())); // the server ignores any other case
        var startedAt = Stopwatch.GetTimestamp();
        Exception? firstError = null;
        Outcome? unconfirmed = null; // the first outcome after which the message may be stored

        for (var attempt = 1; ; attempt++)
        {
            Outcome outcome;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                // Wait for a lost connection as long as NATS.Net does, unless the message may be stored: a single
                // attempt would have failed by now, and a copy sent after the duplicate window is stored twice.
                if (unconfirmed is not null)
                    limit.CancelAfter(RetryTimeout(retryWindow - Stopwatch.GetElapsedTime(startedAt)));
                outcome = await TryOnceAsync(subject, data, serializer, opts, headers, limit.Token).ConfigureAwait(false);
                if (outcome.Error is OperationCanceledException && limit.IsCancellationRequested)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new TaskCanceledException(outcome.Error.Message, outcome.Error, cancellationToken);
                    outcome = new(null, new NatsJSPublishNoResponseException());
                }
            }

            // The server is still storing our earlier attempt, so this is neither a refusal nor a success. Clusters
            // before 2.11 say so with sequence 0.
            var inProcess = unconfirmed is not null && outcome.Ack is { Error.ErrCode: DuplicateInProcess } or { Error: null, Duplicate: true, Seq: 0 };
            if (!inProcess && outcome.Ack is { Error: null } stored)
                return unconfirmed is not null && stored.Duplicate ? stored with { Duplicate = false } : stored; // our own copy

            firstError ??= outcome.Error;
            if (outcome.MayBeStored)
                unconfirmed ??= outcome;

            var canRetry = outcome.NoResponders
                ? attempt <= Math.Max(maxRetryAttempts, opts.RetryAttempts - 1)
                : attempt <= maxRetryAttempts && hasId && (inProcess || IsTransient(outcome));
            var delay = RetryDelay.After(attempt, opts.RetryWaitBetweenAttempts, Max(MaxDelay, opts.RetryWaitBetweenAttempts));
            if (!canRetry || Stopwatch.GetElapsedTime(startedAt) + delay >= retryWindow)
            {
                if ((inProcess ? unconfirmed!.Ack : outcome.Ack) is { } answer)
                    return answer;
                ExceptionDispatchInfo.Throw(firstError!);
            }

            Connection.Opts.LoggerFactory.CreateLogger<CloopsNatsClient>().Log(
                attempt == 1 ? LogLevel.Warning : LogLevel.Debug,
                "JetStream publish on {Subject} was not confirmed, attempt {Attempt}: {Error}. Trying again in {Delay}",
                subject, attempt, outcome.Ack?.Error?.Description ?? outcome.Error?.Message, delay);
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    ValueTask<NatsResult<PubAckResponse>> INatsJSContext.TryPublishAsync<T>(
        string subject,
        T? data,
        INatsSerialize<T>? serializer,
        NatsJSPubOpts? opts,
        NatsHeaders? headers,
        CancellationToken cancellationToken)
        where T : default
        => TryPublishAsync(subject, data, serializer, SendOnceIfPooled(data, opts), headers, cancellationToken);

    private static NatsJSPubOpts? SendOnceIfPooled<T>(T? data, NatsJSPubOpts? opts)
        => data is IMemoryOwner<byte> ? (opts ?? NatsJSPubOpts.Default) with { RetryAttempts = 1 } : opts;

    /// <summary>
    /// One attempt of NATS.Net's <c>TryPublishAsync</c>, which reports no responders and a missing answer as the
    /// same error. Only the first proves that nothing was stored.
    /// </summary>
    private async ValueTask<Outcome> TryOnceAsync<T>(string subject, T? data, INatsSerialize<T>? serializer, NatsJSPubOpts opts, NatsHeaders? headers, CancellationToken ct)
    {
        try
        {
            var reply = await Connection.RequestAsync(
                subject,
                data,
                headers,
                serializer,
                NatsJSJsonSerializer<PubAckResponse>.Default,
                opts,
                new NatsSubOpts { Timeout = Opts.RequestTimeout, ThrowIfNoResponders = false },
                ct).ConfigureAwait(false);
            if (reply.HasNoResponders)
                return new(null, new NatsJSPublishNoResponseException(), NoResponders: true);

            return reply.Data is { } ack ? new(ack, null) : new(null, new NatsJSException("No response data received"));
        }
        catch (NatsNoReplyException)
        {
            return new(null, new NatsJSPublishNoResponseException());
        }
        catch (Exception ex)
        {
            return new(null, ex);
        }
    }

    private bool IsTransient(Outcome outcome) => outcome.Ack?.Error is { } refusal
        ? TransientNatsErrors.IsTransient(refusal)
        : TransientNatsErrors.IsTransient(outcome.Error!, Connection.Opts);

    /// <summary>The headers NATS.Net adds for <paramref name="opts"/>, in a copy: it writes them into the caller's object.</summary>
    private static NatsHeaders? WithPublishHeaders(NatsJSPubOpts opts, NatsHeaders? headers)
    {
        (string Name, string? Value)[] added =
        [
            (NatsDeadLetterHeaders.MsgId, opts.MsgId),
            ("Nats-Expected-Last-Msg-Id", opts.ExpectedLastMsgId),
            ("Nats-Expected-Stream", opts.ExpectedStream),
            ("Nats-Expected-Last-Sequence", opts.ExpectedLastSequence?.ToString()),
            ("Nats-Expected-Last-Subject-Sequence", opts.ExpectedLastSubjectSequence?.ToString()),
            ("Nats-Expected-Last-Subject-Sequence-Subject", opts.ExpectedLastSubjectSequenceSubject),
        ];
        if (added.All(header => header.Value is null))
            return headers;

        var copy = new NatsHeaders(caseSensitive: true);
        foreach (var (name, value) in headers ?? [])
            copy[name] = value;
        foreach (var (name, value) in added)
        {
            if (value is not null)
                copy[name] = value;
        }

        return copy;
    }

    /// <summary>The time for a retry of a message that may be stored: <c>RequestTimeout</c>, or what is left of the window.</summary>
    private TimeSpan RetryTimeout(TimeSpan left)
        => Opts.RequestTimeout != Timeout.InfiniteTimeSpan && Opts.RequestTimeout < left ? Opts.RequestTimeout : Max(left, TimeSpan.Zero);

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>How one attempt ended: with the server's answer, or with an error.</summary>
    private sealed record Outcome(PubAckResponse? Ack, Exception? Error, bool NoResponders = false)
    {
        /// <summary>No answer came, or the store was closing while it wrote the message.</summary>
        internal bool MayBeStored => Error is not null ? !NoResponders : Ack!.Error is { } refusal && TransientNatsErrors.IsStoreClosed(refusal);
    }
}
