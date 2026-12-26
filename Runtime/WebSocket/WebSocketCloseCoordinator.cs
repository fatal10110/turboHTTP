using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// How a <see cref="WebSocketConnection"/> ends: the closing handshake (RFC 6455 section 7), started by either side,
    /// the failure and abort paths, and the one <see cref="FinalizeClose"/> they all reach. It owns the close status and
    /// the flags that make each step happen once. The connection keeps its state, its stream and its receive loop;
    /// <see cref="FinalizeClose"/> tells it to release them.
    /// </summary>
    internal sealed class WebSocketCloseCoordinator
    {
        private readonly WebSocketConnection _connection;
        private readonly WebSocketSendPipeline _sendPipeline;

        // Set once by Open, before the connection leaves Connecting.
        private WebSocketConnectionOptions _options;

        // Interlocked owned: 0 -> 1 once, by the caller that writes the Close frame; read by senders.
        private int _closeFrameSent;

        // Interlocked owned: 0 -> 1 once, by the caller whose FinalizeClose runs.
        private int _finalized;

        // Written once by the caller that won _finalized and read from user threads, Volatile (#1126).
        // _closeStatus is the final status, published as one immutable holder (a struct of two fields plus a
        // flag could be read torn).
        private Exception _terminalError;
        private CloseStatusHolder _closeStatus;

        // The first valid Close frame the peer sent: it is the connection close code (RFC 6455 section 7.1.5,
        // #1127). Set once by the receive loop (Interlocked), read from any thread (Volatile).
        private CloseStatusHolder _receivedCloseStatus;

        // Completed once, by the receive loop after it set _receivedCloseStatus or by FinalizeClose after it set
        // _closeStatus: a released CloseAsync reads that status. Continuations run asynchronously.
        private readonly TaskCompletionSource<WebSocketCloseStatus> _remoteCloseTcs =
            new TaskCompletionSource<WebSocketCloseStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        // #1123: completed by the first local close (CloseAsync, DisposeAsync). From then on the receive loop no
        // longer waits for room in the receive queue: a data message that does not fit is discarded so the loop
        // reaches the peer's Close. Never reset; continuations run asynchronously.
        private readonly TaskCompletionSource<bool> _localCloseStarted =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal WebSocketCloseCoordinator(WebSocketConnection connection, WebSocketSendPipeline sendPipeline)
        {
            _connection = connection;
            _sendPipeline = sendPipeline;
        }

        /// <summary>True from the start of the one finalization on.</summary>
        internal bool IsFinalized => Volatile.Read(ref _finalized) != 0;

        /// <summary>True once a Close frame was sent or is about to be: no data frame may follow it.</summary>
        internal bool CloseFrameSent => Volatile.Read(ref _closeFrameSent) != 0;

        internal Exception TerminalError => Volatile.Read(ref _terminalError);

        /// <summary>Completes once a local close starts (#1123).</summary>
        internal Task LocalCloseStarted => _localCloseStarted.Task;

        /// <summary>Called once by ConnectAsync, before anything can be sent or received.</summary>
        internal void Open(WebSocketConnectionOptions options)
        {
            _options = options;
        }

        /// <summary>
        /// The final close status once FinalizeClose ran, else the status of the peer's Close frame if one was
        /// received, else null. Each holder is published whole, so code and reason always belong together (#1126).
        /// </summary>
        internal WebSocketCloseStatus? ReadStatus()
        {
            var holder = Volatile.Read(ref _closeStatus) ?? Volatile.Read(ref _receivedCloseStatus);
            return holder?.Value;
        }

        /// <summary>
        /// The closing handshake (RFC 6455 section 7.1.2) behind <c>CloseAsync</c> and <c>DisposeAsync</c> of the
        /// connection. It does not check whether the connection is disposed: <c>DisposeAsync</c> marks the
        /// connection disposed first, so concurrent sends fail, and then still sends its Close frame (#301).
        /// The caller validated <paramref name="code"/>. A None or Connecting connection is left to the caller.
        /// </summary>
        internal async Task CloseAsync(WebSocketCloseCode code, string reason, CancellationToken ct)
        {
            var state = _connection.State;
            if (state == WebSocketState.Closed || state == WebSocketState.None || state == WebSocketState.Connecting)
                return;

            if (state == WebSocketState.Open)
            {
                _ = _connection.TryTransitionState(WebSocketState.Open, WebSocketState.Closing);
            }

            // #1123: from here the receive loop stops waiting for room in a full receive queue, so it reaches the
            // peer's Close instead of holding the closing handshake until CloseHandshakeTimeout.
            _localCloseStarted.TrySetResult(true);

            // Zero means no limit, as on the reply and protocol-error paths (#1122): only ct bounds the close.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(WebSocketConnection.GetCloseHandshakeLimit(_options));
            var closeToken = timeoutCts.Token;

            bool timedOut = false;
            try
            {
                // A Close write stalled on TCP backpressure can ignore its token, and so can the frame lock held by
                // a stalled data write (#1374). When the close token fires (the handshake timeout, or the caller's
                // token, which carries DisposeAsync's budget) the connection is aborted, as SendCloseAndFinalizeAsync
                // does: disposing the stream faults the write (RFC 6455 section 7.1.1). Only the send is covered;
                // the wait for the peer's Close below honours the token itself.
                using (closeToken.Register(
                    static state =>
                    {
                        var (coordinator, callerToken) = ((WebSocketCloseCoordinator, CancellationToken))state;
                        if (callerToken.IsCancellationRequested)
                            coordinator.AbortCanceledClose();
                        else
                            coordinator.Abort();
                    },
                    (this, ct)))
                {
                    await SendCloseFrameIfNeededAsync(code, reason, closeToken).ConfigureAwait(false);
                }

                await WebSocketConnection.AwaitWithCancellation(_remoteCloseTcs.Task, closeToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException || closeToken.IsCancellationRequested)
            {
                // One clause (IL2CPP filtered-try behavior, #320). A write faulted by the abort above surfaces as a
                // SendFailed WebSocketException; once the close token fired it means the same as a cancellation.
                if (!ct.IsCancellationRequested)
                {
                    timedOut = true;
                }
                else
                {
                    // A canceled close must not leave the connection half-closed in Closing (#86).
                    AbortCanceledClose();
                    if (ex is OperationCanceledException)
                        throw;

                    throw new OperationCanceledException(
                        "WebSocket close was canceled; the connection was aborted.", ex, ct);
                }
            }

            if (timedOut)
            {
                Abort();
                return;
            }

            // The peer's Close arrived. The receive loop now waits, bounded by CloseHandshakeTimeout, for
            // the server to close TCP first (RFC 6455 section 7.1.1) and then finalizes.
            var receiveLoopTask = _connection.ReceiveLoopTask;
            if (receiveLoopTask != null)
            {
                try
                {
                    await WebSocketConnection.AwaitWithCancellation(receiveLoopTask, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    AbortCanceledClose();
                    throw;
                }
            }

            var closeStatus = ReadStatus() ?? new WebSocketCloseStatus(code, reason ?? string.Empty);

            FinalizeClose(closeStatus, null);
        }

        private void AbortCanceledClose()
        {
            FinalizeClose(
                new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "WebSocket close was canceled; the connection was aborted."));
        }

        /// <summary>Finalizes the connection as aborted (1006) unless it is closed already.</summary>
        internal void Abort()
        {
            if (_connection.State == WebSocketState.Closed)
                return;

            FinalizeClose(
                new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                new WebSocketException(WebSocketError.ConnectionClosed, "WebSocket connection aborted."));
        }

        /// <summary>
        /// Handles the peer's Close frame on the receive loop: publishes its status, releases a waiting
        /// <see cref="CloseAsync"/>, moves an Open connection to Closing and writes the reply, unless a Close frame
        /// was sent already.
        /// </summary>
        internal async Task AnswerPeerCloseAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            var remoteStatus = ParseCloseStatus(payload);

            // RFC 6455 section 7.1.5: the first valid Close received is the connection close code, also
            // when the reply below fails or times out (#1127). Published whole (#1126) before a waiting
            // CloseAsync is released, so it reads this status.
            Interlocked.CompareExchange(ref _receivedCloseStatus, new CloseStatusHolder(remoteStatus), null);
            _remoteCloseTcs.TrySetResult(remoteStatus);

            if (_connection.State == WebSocketState.Open)
                _ = _connection.TryTransitionState(WebSocketState.Open, WebSocketState.Closing);

            // RFC 6455 section 5.5.1: the reply echoes the received status code; a Close without
            // a body (1005 locally, never sent on the wire, 7.4.1) is answered with an empty one.
            WebSocketCloseCode? replyCode = remoteStatus.Code == WebSocketCloseCode.NoStatusReceived
                ? (WebSocketCloseCode?)null
                : remoteStatus.Code;

            using var replyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            replyCts.CancelAfter(WebSocketConnection.GetCloseHandshakeLimit(_options));

            // The reply can stall on TCP backpressure and ignore its token like CloseAsync's own Close
            // write (#1374): when the reply budget expires the connection is aborted, which disposes the
            // stream and faults the write, so this loop ends and a CloseAsync waiting on it returns.
            using (replyCts.Token.Register(
                static state => ((WebSocketCloseCoordinator)state).Abort(),
                this))
            {
                await SendCloseFrameIfNeededAsync(replyCode, string.Empty, replyCts.Token)
                    .ConfigureAwait(false);
            }
        }

        private static WebSocketCloseStatus ParseCloseStatus(ReadOnlyMemory<byte> payload)
        {
            if (payload.Length == 0)
                return new WebSocketCloseStatus(WebSocketCloseCode.NoStatusReceived);

            if (payload.Length == 1)
            {
                throw new WebSocketProtocolException(
                    WebSocketError.InvalidFrame,
                    "Close frame payload of 1 byte is invalid.",
                    WebSocketCloseCode.ProtocolError);
            }

            ushort code = BinaryPrimitives.ReadUInt16BigEndian(payload.Span.Slice(0, 2));
            if (!WebSocketConstants.ValidateCloseCode(code, allowReservedLocal: false))
            {
                throw new WebSocketProtocolException(
                    WebSocketError.InvalidCloseCode,
                    "Received invalid close status code.",
                    WebSocketCloseCode.ProtocolError);
            }

            string reason = string.Empty;
            if (payload.Length > 2)
            {
                try
                {
                    reason = WebSocketConstants.StrictUtf8.GetString(payload.Slice(2).Span);
                }
                catch (Exception ex)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.InvalidUtf8,
                        "Close frame reason is not valid UTF-8.",
                        WebSocketCloseCode.InvalidPayload,
                        ex);
                }
            }

            return new WebSocketCloseStatus((WebSocketCloseCode)code, reason);
        }

        /// <summary>Fails the connection on a protocol violation found by the receive loop.</summary>
        internal async Task FailAsync(WebSocketProtocolException ex, CancellationToken ct)
        {
            // The specific error the reader or assembler raised stays observable (#1139).
            var error = new WebSocketException(
                ex.Error,
                ex.Message,
                ex,
                ex.CloseCode);

            await SendCloseAndFinalizeAsync(new WebSocketCloseStatus(ex.CloseCode), error, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Fails the connection with <paramref name="error"/> after a best-effort Close frame carrying
        /// <paramref name="status"/> (RFC 6455 section 7.1.7): used on protocol violations and on an idle timeout.
        /// </summary>
        internal async Task SendCloseAndFinalizeAsync(
            WebSocketCloseStatus status,
            WebSocketException error,
            CancellationToken ct)
        {
            // The Close waits for an in-flight message and the frame lock, either of which a data write stalled
            // on TCP backpressure can hold indefinitely: bound it by CloseHandshakeTimeout (#1129). On timeout
            // the connection is finalized, and disposing the stream faults a write that ignores the token.
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(WebSocketConnection.GetCloseHandshakeLimit(_options));

            using var finalizeOnTimeout = closeCts.Token.Register(
                static state =>
                {
                    var (coordinator, closeStatus, terminal) =
                        ((WebSocketCloseCoordinator, WebSocketCloseStatus, WebSocketException))state;
                    coordinator.FinalizeClose(closeStatus, terminal);
                },
                (this, status, error));

            try
            {
                if (_connection.State == WebSocketState.Open)
                    _ = _connection.TryTransitionState(WebSocketState.Open, WebSocketState.Closing);

                await SendCloseFrameIfNeededAsync(status.Code, status.Reason ?? string.Empty, closeCts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best effort: the connection is finalized below either way.
            }

            FinalizeClose(status, error);
        }

        /// <summary>
        /// Waits, bounded by <c>CloseHandshakeTimeout</c> (zero: no limit), for the server to close the TCP connection after
        /// the Close exchange (RFC 6455 section 7.1.1: the server closes first; the client may close after a
        /// timeout). Anything the server still sends is discarded.
        /// </summary>
        internal async Task AwaitServerTransportCloseAsync(CancellationToken ct)
        {
            var stream = _connection.TransportStream;
            if (stream == null)
                return;

            // Zero means no limit, as in CloseAsync (#1122): only ct (close or dispose) ends the wait.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timerHook = _connection.TransportCloseTimerTestHook;
            if (timerHook != null)
                timerHook(timeoutCts);
            else
                timeoutCts.CancelAfter(WebSocketConnection.GetCloseHandshakeLimit(_options));

            // Disposing the stream faults a read the platform does not cancel (#226), so the read below
            // always completes before its buffer is returned. The read is the receive loop's: it is
            // recorded until the loop ended before the stream closes under it (#375).
            using var closeOnTimeout = timeoutCts.Token.Register(
                static state =>
                {
                    var (connection, closing) = ((WebSocketConnection, Stream))state;
                    connection.TrackAbandonedReceiveLoop();
                    WebSocketConnection.SafeDispose(closing);
                },
                (_connection, stream));

            byte[] buffer = ByteArrayPool.Rent(256);
            try
            {
                while (await stream.ReadAsync(buffer, 0, buffer.Length, timeoutCts.Token).ConfigureAwait(false) > 0)
                {
                }
            }
            catch (Exception)
            {
                // Timeout, abort or reset: the close handshake itself already completed.
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        private Task SendCloseFrameIfNeededAsync(WebSocketCloseCode? code, string reason, CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _closeFrameSent, 1, 0) != 0)
                return Task.CompletedTask;

            return _sendPipeline.SendCloseAsync(code, reason, ct);
        }

        /// <summary>
        /// Ends the connection. The first call publishes the close status (the peer's, if its Close arrived) and has the
        /// connection release what it owns; every later call, from whichever side of a race, does nothing.
        /// </summary>
        internal void FinalizeClose(WebSocketCloseStatus status, Exception terminalError)
        {
            if (Interlocked.CompareExchange(ref _finalized, 1, 0) != 0)
                return;

            // #1480: pending diagnostics are dropped and later posts refused; a value the worker already took
            // may still be raised once.
            _connection.StopDiagnostics();

            // RFC 6455 section 7.1.5 (#1127): once a valid Close frame was received its status is the connection
            // close code, whatever ends the connection afterwards (a failed or timed-out reply, a reset before the
            // server's FIN, an abort). The peer closed cleanly, so none of those is a connection failure: no
            // terminal error and no Error event.
            var received = Volatile.Read(ref _receivedCloseStatus);
            if (received != null)
            {
                status = received.Value;
                terminalError = null;
            }

            // #1126: one immutable holder, published whole; FinalizeClose runs once (_finalized).
            Volatile.Write(ref _closeStatus, new CloseStatusHolder(status));

            if (terminalError != null)
                Volatile.Write(ref _terminalError, terminalError);

            // #1116: Error and StateChanged(Closed) are raised once the teardown below is done, so a
            // throwing (or re-entrant) handler cannot leave the connection half finalized.
            _remoteCloseTcs.TrySetResult(status);

            _connection.ReleaseAfterClose(terminalError);
        }

        private sealed class CloseStatusHolder
        {
            public CloseStatusHolder(WebSocketCloseStatus value)
            {
                Value = value;
            }

            public WebSocketCloseStatus Value { get; }
        }
    }
}
