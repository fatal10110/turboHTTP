using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Proxy;

namespace TurboHTTP.Transport.Http1
{
    /// <summary>
    /// What an <see cref="Http11Exchange"/> needs beyond the stream, the reader and the request: the
    /// streaming options (body write buffers, the Expect: 100-continue wait, the response head
    /// limits), the first-byte watchdog of a reused connection, and how to close the connection when a
    /// pending read must end.
    /// </summary>
    internal readonly struct Http11ExchangeOptions
    {
        /// <param name="streamingOptions">Request body buffers, <see cref="StreamingOptions.ExpectContinueTimeoutMs"/> and the response head limits; must not be null.</param>
        /// <param name="firstByteTimeout">
        /// The reused-connection first-byte watchdog (#47); zero, negative or
        /// <see cref="Timeout.InfiniteTimeSpan"/> = not armed. An armed one needs <paramref name="deadline"/>.
        /// </param>
        /// <param name="abortConnection">
        /// Closes the connection so a pending read ends (Mono and IL2CPP ignore a read token once the
        /// read is pending), called with <paramref name="connectionState"/>; null disposes the stream.
        /// </param>
        /// <param name="connectionState">State passed to <paramref name="abortConnection"/>.</param>
        /// <param name="earlyResponseSocket">
        /// The connection's socket, or null: the one-shot body writer checks it for an early final
        /// non-2xx response between chunks and slices (RFC 9112 Section 9.5, #1164).
        /// </param>
        /// <param name="earlyResponseOverTls">
        /// True when the stream is TLS over <paramref name="earlyResponseSocket"/>: the socket holds
        /// ciphertext, so received bytes start one head read through the reader instead of a peek
        /// (<see cref="Http11TlsEarlyResponseRead"/>, #1470).
        /// </param>
        /// <param name="hop">The proxy hop the request head is written for (#834); the default is a direct request.</param>
        /// <param name="deadline">
        /// Owns the token the exchange runs with; the first-byte watchdog borrows its timer (#823). Null when no
        /// watchdog is armed.
        /// </param>
        internal Http11ExchangeOptions(
            StreamingOptions streamingOptions,
            TimeSpan firstByteTimeout = default,
            Action<object> abortConnection = null,
            object connectionState = null,
            Socket earlyResponseSocket = null,
            bool earlyResponseOverTls = false,
            ProxyHop hop = default,
            RequestDeadline deadline = null)
        {
            StreamingOptions = streamingOptions ?? throw new ArgumentNullException(nameof(streamingOptions));
            FirstByteTimeout = firstByteTimeout;
            AbortConnection = abortConnection;
            ConnectionState = connectionState;
            EarlyResponseSocket = earlyResponseSocket;
            EarlyResponseOverTls = earlyResponseOverTls;
            Hop = hop;
            Deadline = deadline;
            if (IsFirstByteWatchdogArmed && deadline == null)
                throw new ArgumentNullException(nameof(deadline), "The first-byte watchdog needs the request's deadline.");
        }

        internal StreamingOptions StreamingOptions { get; }
        internal TimeSpan FirstByteTimeout { get; }
        internal Action<object> AbortConnection { get; }
        internal object ConnectionState { get; }
        internal Socket EarlyResponseSocket { get; }
        internal bool EarlyResponseOverTls { get; }
        internal ProxyHop Hop { get; }
        internal RequestDeadline Deadline { get; }

        internal bool IsFirstByteWatchdogArmed =>
            FirstByteTimeout > TimeSpan.Zero && FirstByteTimeout != Timeout.InfiniteTimeSpan;
    }

    /// <summary>
    /// One HTTP/1.1 request/response-head exchange over a connected stream (#675): writes the request
    /// (one shot, or head first and the body after 100 Continue, RFC 9110 Section 10.1.1), reads past
    /// interim 1xx responses (RFC 9110 Section 15.2) and returns the final head. It knows no pool,
    /// lease or retry: the caller decides about stale-connection retries, the 417 repeat and where
    /// the connection goes.
    /// </summary>
    internal static class Http11Exchange
    {
        // Upper bound on waiting for a read the exchange aborted by closing its connection.
        internal static readonly TimeSpan AbortedReadDrainTimeout = TimeSpan.FromSeconds(2);

        private static readonly Action<object> DisposeStream = static state => ((Stream)state).Dispose();

        /// <summary>
        /// Step 1 of an exchange: sends <paramref name="request"/> on <paramref name="stream"/>. Returns the final
        /// response head when sending already needed it (an <c>Expect: 100-continue</c> request, a failed body
        /// write), else null: then the caller awaits <see cref="WaitForFirstByteAsync"/> and passes its outcome to
        /// <see cref="ReadHeadAsync"/>.
        /// <para>
        /// The three steps are one exchange, split so that the one long wait, for the response, suspends the
        /// caller's state machine and none here (#120): the steps around it usually complete synchronously. All
        /// take the same reader (over <paramref name="stream"/>), options, write state and token. The exchange owns
        /// the reader from this call on: the returned head owns it, and a step that fails releases it (or, when a
        /// read it could not stop still writes into it, leaves it to the GC).
        /// </para>
        /// </summary>
        internal static ValueTask<ParsedResponseHead> SendRequestAsync(
            Stream stream,
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            if (stream == null || request == null || requestWriteState == null || options.StreamingOptions == null)
            {
                reader.Dispose(); // owned from the start, so released on this path too
                if (stream == null)
                    throw new ArgumentNullException(nameof(stream));
                if (request == null)
                    throw new ArgumentNullException(nameof(request));
                if (requestWriteState == null)
                    throw new ArgumentNullException(nameof(requestWriteState));
                throw new ArgumentException("The exchange options carry no StreamingOptions.", nameof(options));
            }

            return ExpectContinueHelper.ShouldAwaitExpectContinue(request)
                ? new ValueTask<ParsedResponseHead>(
                    SendWithExpectContinueAsync(stream, reader, request, options, context, requestWriteState, ct))
                : SendOneShotAsync(stream, reader, request, options, context, requestWriteState, ct);
        }

        private static async ValueTask<ParsedResponseHead> SendOneShotAsync(
            Stream stream,
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct)
        {
            bool readerOwned = true;
            try
            {
                context?.RecordEvent("TransportSending");
                // TLS (#1470): the early-response check may start the head read during the upload; that
                // read is owned by the exchange until its head is returned, disposed or the read is drained.
                requestWriteState.TlsEarlyResponse = Http11TlsEarlyResponseRead.CreateFor(
                    reader, request, options, context, requestWriteState, ct);
                Exception sendException = null;
                try
                {
                    await Http11RequestSerializer.SerializeAsync(
                            request,
                            stream,
                            ct,
                            requestWriteState,
                            options.StreamingOptions,
                            options.EarlyResponseOverTls ? null : options.EarlyResponseSocket,
                            requestWriteState.TlsEarlyResponse,
                            options.Hop)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && !requestWriteState.BodySourceFailed
                    && IsConnectionWriteFailure(ex))
                {
                    sendException = ex;
                }
                finally
                {
                    RecordRequestBodyBytesSent(context, requestWriteState);
                }

                context?.RecordEvent("TransportReceiving");
                var head = sendException == null
                    ? null
                    : await ReadFinalHeadAfterSendFailureAsync(
                            reader,
                            request,
                            options,
                            context,
                            sendException,
                            requestWriteState.TlsEarlyResponse?.PendingHead,
                            ct)
                        .ConfigureAwait(false);
                readerOwned = false; // the head, or the next step, owns the reader now
                return head;
            }
            finally
            {
                if (readerOwned)
                    await ReleaseReaderAsync(stream, reader, options, requestWriteState).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Step 2: the one wait of the head read (#120). Await it once, catch what it throws and call
        /// <see cref="ReadHeadAsync"/> right after it, whatever the outcome: that step ends the first-byte watchdog
        /// this one starts. The parser then finds a head that came in one piece buffered and completes synchronously.
        /// A stream that ended also ends the wait: <see cref="Http11ResponseParser"/> reports it.
        /// </summary>
        internal static ValueTask<bool> WaitForFirstByteAsync(
            BufferedStreamReader reader,
            in Http11ExchangeOptions options,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct)
        {
            // A head read the TLS early-response check already started owns the reader (#1470): the watchdog waits
            // for its first plaintext byte, not for its final head (an interim 1xx proves the peer alive).
            var firstByteOfEarlyRead = requestWriteState.TlsEarlyResponse?.FirstResponseByte;
            if (options.IsFirstByteWatchdogArmed)
                options.Deadline.BeginFirstByteWait(options.FirstByteTimeout);
            else if (firstByteOfEarlyRead != null)
                return new ValueTask<bool>(true);

            return firstByteOfEarlyRead != null
                ? new ValueTask<bool>(firstByteOfEarlyRead)
                : reader.EnsureBufferedAsync(ct);
        }

        /// <summary>
        /// Step 3: settles the wait of <see cref="WaitForFirstByteAsync"/>, which failed with
        /// <paramref name="waitFailure"/> or null, and returns the final response head.
        /// </summary>
        internal static async ValueTask<ParsedResponseHead> ReadHeadAsync(
            Stream stream,
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            Exception waitFailure,
            CancellationToken ct)
        {
            bool readerOwned = true;
            try
            {
                // Asks the deadline, not the options: it knows whether step 2 armed the watchdog.
                if (options.Deadline != null)
                    EndFirstByteWait(stream, options, waitFailure, ct);
                else if (waitFailure != null)
                    ExceptionDispatchInfo.Capture(waitFailure).Throw();

                // The head read the TLS early-response check started, if any: the head is read once.
                var earlyHeadRead = requestWriteState.TlsEarlyResponse?.PendingHead;
                var headRead = earlyHeadRead != null
                    ? new ValueTask<ParsedResponseHead>(earlyHeadRead)
                    : Http11ResponseParser.ParseHeadAsync(
                        reader, request.Method, ct, context, options: options.StreamingOptions);
                var head = await headRead.ConfigureAwait(false);

                // The body writer stopped for this final response (RFC 9112 Section 9.5, #1164): the
                // request on the wire is incomplete, so the connection closes after the response.
                if (requestWriteState.StoppedForEarlyResponse)
                {
                    context?.RecordEvent("TransportEarlyResponse");
                    head.KeepAlive = false;
                }

                readerOwned = false; // the head owns the reader now
                return head;
            }
            finally
            {
                if (readerOwned)
                    await ReleaseReaderAsync(stream, reader, options, requestWriteState).ConfigureAwait(false);
            }
        }

        /// <summary>Releases the reader of a failed exchange, after the head read a TLS early-response check started.</summary>
        private static async ValueTask ReleaseReaderAsync(
            Stream stream,
            BufferedStreamReader reader,
            Http11ExchangeOptions options,
            Http11RequestWriteState requestWriteState)
        {
            var earlyHeadRead = requestWriteState.TlsEarlyResponse?.PendingHead;
            if (earlyHeadRead != null &&
                !await ReleaseEarlyHeadReadAsync(earlyHeadRead, stream, options).ConfigureAwait(false))
            {
                return;
            }

            // Idempotent: a helper that disposed a head it had built also released the reader.
            reader.Dispose();
        }

        /// <summary>
        /// Releases the head read a TLS early-response check started when the exchange fails before it
        /// returned that head (#1470): a pending read is ended by closing the connection and drained,
        /// a head it produced is disposed (it owns the reader). Returns false when the read outlived
        /// the bounded wait: it may still write into the reader buffer, which is then left to the GC.
        /// </summary>
        private static async Task<bool> ReleaseEarlyHeadReadAsync(
            Task<ParsedResponseHead> earlyHeadRead,
            Stream stream,
            Http11ExchangeOptions options)
        {
            if (!earlyHeadRead.IsCompleted)
            {
                AbortConnection(stream, options);
                if (!await WaitForAbortedReadAsync(earlyHeadRead).ConfigureAwait(false))
                    return false;
            }

            if (earlyHeadRead.Status == TaskStatus.RanToCompletion)
                (await earlyHeadRead.ConfigureAwait(false)).Dispose();
            else
                _ = earlyHeadRead.Exception;
            return true;
        }

        /// <summary>
        /// Settles the wait for the first response byte on a reused connection (#47), which
        /// <see cref="RequestDeadline.BeginFirstByteWait"/> bounded and which ended with <paramref name="failure"/>, or
        /// null. Expiry cancelled <paramref name="ct"/>, the token of <see cref="Http11ExchangeOptions.Deadline"/>: that
        /// ends the wait even on Mono and IL2CPP, where the socket read ignores its token once it is pending. The
        /// connection is then closed (<see cref="Http11ExchangeOptions.AbortConnection"/>) and the expiry surfaces as an
        /// <see cref="IOException"/>, which the stale-connection retry treats like a connection the server
        /// closed while idle. The abandoned head read keeps the old socket's
        /// descriptor open until it ended (HoldingNetworkStream, #384), so the retry socket cannot reuse
        /// its number while IL2CPP's selector still holds the read's job; the read is also recorded by
        /// the race (AbandonedSocketIo), which delays the retry socket by at most its settle bound.
        /// Caller cancellation, transport dispose and the request timeout keep their own handling.
        /// </summary>
        private static void EndFirstByteWait(
            Stream stream, in Http11ExchangeOptions options, Exception failure, CancellationToken ct)
        {
            // Judged only now, once the wait ended: the bound may expire until then.
            var deadline = options.Deadline;
            if (deadline.EndFirstByteWait())
            {
                if (failure != null)
                    ExceptionDispatchInfo.Capture(failure).Throw();
                return;
            }

            // The bound expired, possibly just after the first byte. A cancel or a dispose that came as well wins.
            if (deadline.IsCancelledByCallerOrTransport)
                throw new OperationCanceledException(ct);
            AbortConnection(stream, options);
            throw new IOException(
                "Reused connection sent no response byte within " +
                options.FirstByteTimeout.TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms.",
                failure);
        }

        private static async Task<ParsedResponseHead> SendWithExpectContinueAsync(
            Stream stream,
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Http11RequestWriteState requestWriteState,
            CancellationToken ct)
        {
            bool readerOwned = true;
            int interim1xxCount = 0;
            var head = new ParsedResponseHead(reader);
            Task pendingHeadRead = null;
            try
            {
                context?.RecordEvent("TransportSending");
                await Http11RequestSerializer.SerializeHeadersAsync(request, stream, ct, options.Hop)
                    .ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                context?.RecordEvent("TransportReceiving");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(options.StreamingOptions.ExpectContinueTimeoutMs);
                var timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token);

                while (true)
                {
                    var initialHeadTask = Http11ResponseParser.ParseNextHeadAsync(
                        head,
                        request.Method,
                        ct,
                        context,
                        options.StreamingOptions);
                    pendingHeadRead = initialHeadTask;

                    var winner = await Task.WhenAny(timeoutTask, initialHeadTask).ConfigureAwait(false);
                    if (winner == initialHeadTask)
                    {
                        await initialHeadTask.ConfigureAwait(false);
                        if (!head.IsInterim)
                        {
                            // Early final response: no body byte was sent.
                            timeoutCts.Cancel();
                            reader.BeginBody();
                            readerOwned = false;
                            return CompleteExpectContinueHead(
                                head,
                                bodyComplete: false,
                                bodySendException: null,
                                context);
                        }

                        interim1xxCount = Http11ResponseParser.CountInterimResponse(
                            interim1xxCount, options.StreamingOptions);
                        if (head.StatusCode != 100)
                        {
                            // Non-100 informational responses do not satisfy Expect: 100-continue.
                            // Keep the original deadline running so a server cannot extend the wait
                            // indefinitely by streaming additional interim responses.
                            continue;
                        }

                        timeoutCts.Cancel();

                        var bodySendException = await TrySendRequestBodyAsync(
                                stream,
                                request,
                                requestWriteState,
                                options.StreamingOptions,
                                ct)
                            .ConfigureAwait(false);

                        var continuedHeadRead = StartExpectContinueFinalHeadRead(
                            reader,
                            request,
                            context,
                            interim1xxCount,
                            bodySendException,
                            options,
                            ct,
                            out int continuedHeadGraceMs);
                        pendingHeadRead = continuedHeadRead;
                        var continuedHead = await AwaitExpectContinueFinalHeadAsync(
                                continuedHeadRead,
                                context,
                                bodySendException,
                                continuedHeadGraceMs,
                                ct)
                            .ConfigureAwait(false);

                        // A throw inside the helper disposes the head and its reader; the finally block's
                        // reader.Dispose is then a no-op (Dispose is idempotent).
                        readerOwned = false;
                        return continuedHead;
                    }

                    // This is the caller's request-scoped cancellation token, not timeoutCts.Token.
                    // The expect-continue timeout already expired if we reached this branch.
                    // A cancellation here leaves initialHeadTask pending; the finally block closes
                    // the connection and waits for that read before the reader buffer is returned.
                    ct.ThrowIfCancellationRequested();

                    var timeoutBodySendException = await TrySendRequestBodyAsync(
                            stream,
                            request,
                            requestWriteState,
                            options.StreamingOptions,
                            ct)
                        .ConfigureAwait(false);

                    // #676: the body send failed and no head arrived during the expect wait. Give a
                    // final response (413, 401, ...) one more expect-continue period, then give up:
                    // the finally block closes the connection and drains the pending read.
                    if (timeoutBodySendException != null &&
                        !await CompletesWithinAsync(
                                initialHeadTask,
                                options.StreamingOptions.ExpectContinueTimeoutMs,
                                ct)
                            .ConfigureAwait(false))
                    {
                        ThrowCapturedBodySendException(timeoutBodySendException, context);
                    }

                    try
                    {
                        await initialHeadTask.ConfigureAwait(false);
                    }
                    catch (Exception responseReadException) when (timeoutBodySendException != null)
                    {
                        ThrowCapturedBodySendException(timeoutBodySendException, context, responseReadException);
                        throw;
                    }

                    if (!head.IsInterim)
                    {
                        reader.BeginBody();
                        readerOwned = false;
                        return CompleteExpectContinueHead(
                            head,
                            bodyComplete: timeoutBodySendException == null,
                            timeoutBodySendException,
                            context);
                    }

                    interim1xxCount = Http11ResponseParser.CountInterimResponse(
                        interim1xxCount, options.StreamingOptions);

                    var finalHeadRead = StartExpectContinueFinalHeadRead(
                        reader,
                        request,
                        context,
                        interim1xxCount,
                        timeoutBodySendException,
                        options,
                        ct,
                        out int finalHeadGraceMs);
                    pendingHeadRead = finalHeadRead;
                    var finalHead = await AwaitExpectContinueFinalHeadAsync(
                            finalHeadRead,
                            context,
                            timeoutBodySendException,
                            finalHeadGraceMs,
                            ct)
                        .ConfigureAwait(false);

                    // A throw inside the helper disposes the head and its reader; the finally block's
                    // reader.Dispose is then a no-op (Dispose is idempotent).
                    readerOwned = false;
                    return finalHead;
                }
            }
            finally
            {
                RecordRequestBodyBytesSent(context, requestWriteState);
                if (readerOwned && pendingHeadRead != null && !pendingHeadRead.IsCompleted)
                {
                    // A head read is still in flight (caller cancellation during the
                    // expect-continue wait; some platform streams ignore the token once a read
                    // started). Close the connection so the read faults, and return the pooled
                    // buffer only after the read stopped writing into it. A read that outlives
                    // the bounded wait keeps its buffer: it is abandoned to the GC, never pooled.
                    AbortConnection(stream, options);
                    readerOwned = await WaitForAbortedReadAsync(pendingHeadRead).ConfigureAwait(false);
                }

                if (readerOwned)
                    reader.Dispose();
            }
        }

        private static void AbortConnection(Stream stream, Http11ExchangeOptions options)
        {
            if (options.AbortConnection != null)
                options.AbortConnection(options.ConnectionState);
            else
                DisposeStream(stream);
        }

        /// <summary>
        /// True when <paramref name="task"/> completed within <paramref name="timeoutMs"/>; false on
        /// expiry or caller cancellation. The task is neither awaited nor observed here.
        /// </summary>
        private static async Task<bool> CompletesWithinAsync(Task task, int timeoutMs, CancellationToken ct)
        {
            if (task.IsCompleted)
                return true;

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var winner = await Task.WhenAny(task, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
            delayCts.Cancel();
            return winner == task;
        }

        private static async Task<bool> WaitForAbortedReadAsync(Task read)
        {
            using var delayCts = new CancellationTokenSource();
            var winner = await Task.WhenAny(read, Task.Delay(AbortedReadDrainTimeout, delayCts.Token))
                .ConfigureAwait(false);
            delayCts.Cancel();
            if (winner == read)
            {
                _ = read.Exception;
                return true;
            }

            _ = read.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return false;
        }

        /// <summary>
        /// Starts the read of the final head after the body was sent (or failed). The caller records
        /// the returned task as its pending head read, so a read abandoned below is drained before the
        /// reader buffer is returned. <paramref name="graceMs"/> bounds the wait when the body send
        /// failed and no response byte is buffered yet (#676, RFC 9110 Section 10.1.1): the server
        /// still waits for the rest of the body, so only a final response already on its way is
        /// worth the request timeout; <see cref="Timeout.Infinite"/> otherwise.
        /// </summary>
        private static Task<ParsedResponseHead> StartExpectContinueFinalHeadRead(
            BufferedStreamReader reader,
            UHttpRequest request,
            RequestContext context,
            int interim1xxCount,
            Exception bodySendException,
            Http11ExchangeOptions options,
            CancellationToken ct,
            out int graceMs)
        {
            // No read is in flight here, so the reader state is ours to inspect.
            graceMs = bodySendException != null && !reader.HasBufferedData
                ? options.StreamingOptions.ExpectContinueTimeoutMs
                : Timeout.Infinite;
            return Http11ResponseParser.ParseHeadAsync(
                reader,
                request.Method,
                ct,
                context,
                initialInterim1xxCount: interim1xxCount,
                options: options.StreamingOptions).AsTask();
        }

        private static async Task<ParsedResponseHead> AwaitExpectContinueFinalHeadAsync(
            Task<ParsedResponseHead> finalHeadRead,
            RequestContext context,
            Exception bodySendException,
            int graceMs,
            CancellationToken ct)
        {
            // #676: no final head within the grace period after a failed body send. Surface the send
            // failure; the caller's finally block closes the connection and drains the read.
            if (bodySendException != null &&
                graceMs != Timeout.Infinite &&
                !await CompletesWithinAsync(finalHeadRead, graceMs, ct).ConfigureAwait(false))
            {
                ThrowCapturedBodySendException(bodySendException, context);
            }

            ParsedResponseHead finalHead;
            try
            {
                finalHead = await finalHeadRead.ConfigureAwait(false);
            }
            catch (Exception responseReadException) when (bodySendException != null)
            {
                ThrowCapturedBodySendException(
                    bodySendException,
                    context,
                    responseReadException);
                throw;
            }

            return CompleteExpectContinueHead(
                finalHead,
                bodyComplete: bodySendException == null,
                bodySendException,
                context);
        }

        /// <summary>
        /// The one-shot path's answer to a failed request write (RFC 9112 Section 9.5, #837): a
        /// server that rejects an upload early (413, 401, ...) and closes has usually sent its final
        /// response before the reset, so the exchange tries to read it (bounded by the request
        /// token) before it surfaces the send failure. The rule for the head is the expect-continue
        /// one: a non-2xx head is returned with KeepAlive=false, a 1xx/2xx head or no head at all
        /// rethrows the original send failure, which keeps the caller's stale-connection replay
        /// decision unchanged. A head over a client limit surfaces as that limit (#644): the server
        /// answered, and a repeat of the request would meet the limit again.
        /// </summary>
        private static async Task<ParsedResponseHead> ReadFinalHeadAfterSendFailureAsync(
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Exception sendException,
            Task<ParsedResponseHead> earlyHeadRead,
            CancellationToken ct)
        {
            ParsedResponseHead finalHead;
            try
            {
                var headRead = earlyHeadRead != null
                    ? new ValueTask<ParsedResponseHead>(earlyHeadRead)
                    : Http11ResponseParser.ParseHeadAsync(
                        reader, request.Method, ct, context, options: options.StreamingOptions);
                finalHead = await headRead.ConfigureAwait(false);
            }
            catch (Exception responseReadException)
            {
                ThrowCapturedBodySendException(sendException, context, responseReadException);
                throw;
            }

            return CompleteExpectContinueHead(finalHead, bodyComplete: false, sendException, context);
        }

        /// <summary>
        /// True when <paramref name="ex"/> looks like a failed write to the connection (a reset or
        /// broken pipe carries a <see cref="SocketException"/> somewhere in its chain). The caller
        /// also requires <see cref="Http11RequestWriteState.BodySourceFailed"/> to be unset: a body
        /// source backed by another socket fails with the same exception shape, and a source
        /// failure leaves the server waiting for the rest of the body, so reading a response would
        /// only wait for the request timeout.
        /// </summary>
        private static bool IsConnectionWriteFailure(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is SocketException)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Applies the single "send failure vs early final response" rule of the expect-continue
        /// path (phase 22b.1). A request whose body was not completely sent never leaves its
        /// connection reusable: the server may still read and discard the declared body
        /// (RFC 9110 sec 10.1.1), so the next request would be consumed as body (RFC 9112 sec 9.3,
        /// 9.6). A non-2xx final response is the server declining the request and is returned to the
        /// caller (RFC 9112 sec 9.5); a 1xx/2xx head cannot vouch for a request whose body failed
        /// to send, so the send failure surfaces instead.
        /// </summary>
        private static ParsedResponseHead CompleteExpectContinueHead(
            ParsedResponseHead head,
            bool bodyComplete,
            Exception bodySendException,
            RequestContext context)
        {
            if (bodyComplete)
                return head;

            head.KeepAlive = false;
            if (bodySendException == null)
                return head;

            if (head.StatusCode < 300)
            {
                using (head)
                {
                    ThrowCapturedBodySendException(
                        bodySendException,
                        context,
                        responseStatusCode: head.StatusCode);
                }
            }

            RecordExpectContinueBodySendFailure(
                bodySendException,
                context,
                responseReadException: null,
                responseStatusCode: head.StatusCode);
            return head;
        }

        /// <summary>
        /// Records and throws the send failure. Returns without throwing when the response head was over
        /// a client limit: the caller then rethrows that non-retryable failure (#644), not the retryable
        /// send failure.
        /// </summary>
        private static void ThrowCapturedBodySendException(
            Exception bodySendException,
            RequestContext context,
            Exception responseReadException = null,
            int? responseStatusCode = null)
        {
            if (bodySendException == null)
                return;

            RecordExpectContinueBodySendFailure(
                bodySendException,
                context,
                responseReadException,
                responseStatusCode);
            if (responseReadException is Http11ResponseException response &&
                response.Kind == Http11FailureKind.LimitExceeded)
            {
                return;
            }

            ExceptionDispatchInfo.Capture(bodySendException).Throw();
        }

        private static void RecordExpectContinueBodySendFailure(
            Exception bodySendException,
            RequestContext context,
            Exception responseReadException,
            int? responseStatusCode)
        {
            if (responseReadException != null)
            {
                bodySendException.Data["TurboHTTP.ExpectContinue.ResponseReadFailureType"] =
                    responseReadException.GetType().FullName ?? responseReadException.GetType().Name;
                bodySendException.Data["TurboHTTP.ExpectContinue.ResponseReadFailureMessage"] =
                    responseReadException.Message;
            }

            Dictionary<string, object> eventData = null;
            if (context != null)
            {
                eventData = new Dictionary<string, object>
                {
                    ["bodyExceptionType"] = bodySendException.GetType().FullName ?? bodySendException.GetType().Name,
                    ["bodyExceptionMessage"] = bodySendException.Message
                };

                if (responseReadException != null)
                {
                    eventData["responseReadExceptionType"] =
                        responseReadException.GetType().FullName ?? responseReadException.GetType().Name;
                    eventData["responseReadExceptionMessage"] = responseReadException.Message;
                }

                if (responseStatusCode.HasValue)
                    eventData["responseStatusCode"] = responseStatusCode.Value;

                context.RecordEvent("TransportExpectContinueBodySendFailed", eventData);
            }
        }

        private static async Task<Exception> TrySendRequestBodyAsync(
            Stream stream,
            UHttpRequest request,
            Http11RequestWriteState requestWriteState,
            StreamingOptions streamingOptions,
            CancellationToken ct)
        {
            try
            {
                // Body-send faults are captured so the expect-continue path can finish any
                // in-flight response parsing and then re-surface the original send failure.
                RequestBodyReadSession openedSession;
                try
                {
                    openedSession = await request.Content.OpenReadSessionAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    requestWriteState?.MarkBodySourceFailed();
                    return Http11RequestException.FromBodySource(ex);
                }

                using var session = openedSession;
                await Http11RequestSerializer.SerializeBodyAsync(
                        stream,
                        request.Content,
                        session,
                        ct,
                        requestWriteState,
                        streamingOptions,
                        request.WithheldTrailerNames)
                    .ConfigureAwait(false);

                // The whole message (for an empty chunked body only its terminator) went to the
                // stream: from here the server may have it, so a non-idempotent request is not
                // replayed (RFC 9110 Section 9.2.2, #665). Marked before the flush, as SerializeAsync does.
                requestWriteState?.MarkMessageWritten();
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>Publishes the request body bytes written so far (TransportBehaviorFlags.RequestBodyBytesSent).</summary>
        internal static void RecordRequestBodyBytesSent(
            RequestContext context,
            Http11RequestWriteState requestWriteState)
        {
            if (context == null || requestWriteState == null)
                return;

            context.SetRequestBodyBytesSent(requestWriteState.BodyBytesWritten);
        }
    }
    /// <summary>
    /// The early final response check of a one-shot upload over TLS (RFC 9112 Section 9.5, #1470).
    /// The socket holds ciphertext (TLS 1.3 session tickets arrive there too), so a peek cannot see a
    /// status line: once <see cref="Socket.Available"/> reports received bytes between body chunks, ONE
    /// head read starts through the exchange's reader, and the body stops once it produced a final
    /// non-2xx head. Records without plaintext (session tickets) leave that read pending while the
    /// upload goes on. Without received bytes the check is one <see cref="Socket.Available"/> query and
    /// allocates nothing. The body writer is the only caller of <see cref="HasFinalNonSuccessHead"/>
    /// (sequential awaits); <see cref="Http11Exchange"/> reads <see cref="PendingHead"/> after the write
    /// ended and owns that read on every path (the head it returns, the send-failure head, the release
    /// on failure or cancellation).
    /// </summary>
    internal sealed class Http11TlsEarlyResponseRead
    {
        private readonly Socket _socket;
        private readonly BufferedStreamReader _reader;
        private readonly HttpMethod _method;
        private readonly RequestContext _context;
        private readonly StreamingOptions _options;
        private readonly CancellationToken _ct;
        private Task<bool> _firstResponseByte;
        private Task<ParsedResponseHead> _pendingHead;
        private int _finalNonSuccess;

        private Http11TlsEarlyResponseRead(
            Socket socket,
            BufferedStreamReader reader,
            HttpMethod method,
            RequestContext context,
            StreamingOptions options,
            CancellationToken ct)
        {
            _socket = socket;
            _reader = reader;
            _method = method;
            _context = context;
            _options = options;
            _ct = ct;
        }

        /// <summary>The head read this check started; null while none started.</summary>
        internal Task<ParsedResponseHead> PendingHead => _pendingHead;

        /// <summary>
        /// The first step of <see cref="PendingHead"/>: completes once the reader holds a response byte
        /// (false at EOF), so the reused-connection first-byte watchdog (#47) waits for the first byte,
        /// not for the final head behind an interim 1xx. Null while no head read started.
        /// </summary>
        internal Task<bool> FirstResponseByte => _firstResponseByte;

        /// <summary>
        /// The check for a one-shot exchange over TLS that writes body bytes after the head; null
        /// otherwise (plaintext, no write state, no body, or a small body sent with the head).
        /// </summary>
        internal static Http11TlsEarlyResponseRead CreateFor(
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Http11RequestWriteState writeState,
            CancellationToken ct)
        {
            if (!options.EarlyResponseOverTls || options.EarlyResponseSocket == null || writeState == null)
                return null;

            var mode = RequestBodyFraming.Resolve(request.Content);
            if (mode.Kind == RequestBodyWriteKind.None)
                return null;
            if (!mode.BufferedBody.IsEmpty &&
                mode.BufferedBody.Length <= options.StreamingOptions.SmallBufferedRequestThresholdBytes)
            {
                return null; // written with the head in one write: there is no point between chunks
            }

            return new Http11TlsEarlyResponseRead(
                options.EarlyResponseSocket, reader, request.Method, context, options.StreamingOptions, ct);
        }

        /// <summary>
        /// True once the head read produced a final non-2xx head; starts that read when the socket
        /// first holds received bytes. An interim 1xx is read past, a 2xx does not stop the body.
        /// </summary>
        internal bool HasFinalNonSuccessHead()
        {
            if (_pendingHead == null)
            {
                if (!HasReceivedBytes(_socket))
                    return false;

                // A Task: this read and the watchdog of the exchange both await it.
                var firstResponseByte = _reader.EnsureBufferedAsync(_ct).AsTask();
                _firstResponseByte = firstResponseByte;
                _pendingHead = ReadHeadAsync(firstResponseByte);
            }

            return Volatile.Read(ref _finalNonSuccess) != 0;
        }

        private async Task<ParsedResponseHead> ReadHeadAsync(Task<bool> firstResponseByte)
        {
            // false = EOF: ParseHeadAsync then reports the connection closed before the status line.
            await firstResponseByte.ConfigureAwait(false);
            var head = await Http11ResponseParser.ParseHeadAsync(_reader, _method, _ct, _context, options: _options)
                .ConfigureAwait(false);
            if (head.StatusCode >= 300)
                Volatile.Write(ref _finalNonSuccess, 1);
            return head;
        }

        private static bool HasReceivedBytes(Socket socket)
        {
            try
            {
                return socket.Available > 0;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
