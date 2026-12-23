using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// The receive front end of <see cref="WebSocketClient"/> and <see cref="ResilientWebSocketClient"/> (#1101):
    /// the client's delivery queue, <c>ReceiveAsync</c>/<c>ReceiveAllAsync</c> exclusivity, the <c>OnMessage</c>
    /// handlers and their dispatch, the pump that feeds the queue, and the ConnectionClosed exception a completed
    /// queue reports.
    /// </summary>
    /// <remarks>
    /// One delivery queue per client (#1099): the queue here holds the <see cref="WebSocketConnectionOptions.ReceiveQueueCapacity"/>
    /// and <see cref="WebSocketConnectionOptions.ReceiveQueueMaxBytes"/> budget. The connection a client reads from is
    /// opened with <see cref="CreateConnectionOptions"/>, so its own queue is a one-message hand-off to the pump and
    /// a stalled consumer parks the connection's read loop once this queue is full: besides this budget at most three
    /// messages are held (the pump's, the hand-off slot's and the parked read loop's).
    /// One pump task per client remains (<see cref="PumpAsync"/>): it decouples the socket reader from
    /// <c>OnMessage</c> dispatch and drop-oldest, which a handler can subscribe to at any time.
    /// <para>
    /// Ownership: the queue reference is swapped by the owning client (under its lock, read with
    /// <see cref="Volatile"/>); the exclusivity flags and the handler list are owned by <see cref="Interlocked"/>.
    /// A message taken by <see cref="PumpAsync"/> is owned by the pump until the queue accepts it, and is disposed
    /// on every path that does not hand it on (enqueue failure, drop-oldest eviction, drain). With
    /// <see cref="WebSocketConnectionOptions.DeliverPooledMessages"/> the pump lends it to the <c>OnMessage</c>
    /// handlers and disposes it when they returned or threw (#1112).
    /// </para>
    /// </remarks>
    internal sealed class WebSocketReceiveFrontEnd
    {
        private static readonly Action<WebSocketMessage> DisposeDroppedMessage = DisposeMessage;

        private readonly Action _ensureCanReceive;
        private readonly Func<WebSocketCloseStatus?> _closeStatusFallback;
        private readonly Action<WebSocketException> _raiseError;

        private BoundedAsyncQueue<WebSocketMessage> _queue;

        // The queue of the last ReceiveAsync/ReceiveAllAsync read: the current queue has a pull consumer once it is
        // this one, so a new connect starts without one (#1112). Written by receivers, read by the pump (Volatile).
        private BoundedAsyncQueue<WebSocketMessage> _pulledQueue;
        private Action<WebSocketMessage> _onMessage;
        private int _receiveInProgress;
        private int _receiveAllInProgress;

        /// <summary>Creates a front end bound to its owner's receive guard, close status and error event.</summary>
        /// <param name="ensureCanReceive">Throws when the owner cannot receive now (disposed, wrong state); runs before every receive.</param>
        /// <param name="closeStatusFallback">The owner's close status for a completed queue whose error carries none; may be null.</param>
        /// <param name="raiseError">Raises the owner's <c>OnError</c> (an <c>OnMessage</c> handler threw).</param>
        public WebSocketReceiveFrontEnd(
            Action ensureCanReceive,
            Func<WebSocketCloseStatus?> closeStatusFallback,
            Action<WebSocketException> raiseError)
        {
            _ensureCanReceive = ensureCanReceive ?? throw new ArgumentNullException(nameof(ensureCanReceive));
            _closeStatusFallback = closeStatusFallback;
            _raiseError = raiseError ?? throw new ArgumentNullException(nameof(raiseError));
        }

        /// <summary>The current delivery queue; null until the owner's first connect.</summary>
        public BoundedAsyncQueue<WebSocketMessage> Queue => Volatile.Read(ref _queue);

        /// <summary>Payload bytes held by the current delivery queue (diagnostics and tests).</summary>
        public long QueuedBytes => Volatile.Read(ref _queue)?.QueuedBytes ?? 0;

        /// <summary>Messages held by the current delivery queue (diagnostics and tests).</summary>
        public int QueuedCount => Volatile.Read(ref _queue)?.Count ?? 0;

        /// <summary>
        /// The options a client opens its connection with: <paramref name="options"/> with a one-message connection
        /// queue, so the client's delivery queue is the only one that holds the receive budget (#1099).
        /// </summary>
        public static WebSocketConnectionOptions CreateConnectionOptions(WebSocketConnectionOptions options)
        {
            var connectionOptions = options.Clone();
            connectionOptions.ReceiveQueueCapacity = 1;
            return connectionOptions;
        }

        /// <summary>
        /// Publishes <paramref name="queue"/> as the delivery queue and returns the previous one, which the caller
        /// completes and drains. Called by the owner under its lock.
        /// </summary>
        public BoundedAsyncQueue<WebSocketMessage> ReplaceQueue(BoundedAsyncQueue<WebSocketMessage> queue)
        {
            return Interlocked.Exchange(ref _queue, queue);
        }

        /// <summary>Completes the current queue; messages already in it stay readable ahead of the error.</summary>
        public void Complete(Exception error)
        {
            Volatile.Read(ref _queue)?.Complete(error);
        }

        /// <summary>Completes the current queue and disposes every message still in it.</summary>
        public void CompleteAndDrain(Exception error)
        {
            CompleteAndDrain(Volatile.Read(ref _queue), error);
        }

        public static void CompleteAndDrain(BoundedAsyncQueue<WebSocketMessage> queue, Exception error)
        {
            if (queue == null)
                return;

            queue.Complete(error);
            queue.Drain(DisposeDroppedMessage);
        }

        /// <summary>True while at least one <c>OnMessage</c> handler is subscribed (the pump is in event mode).</summary>
        public bool HasMessageHandlers => Volatile.Read(ref _onMessage) != null;

        public void AddHandler(Action<WebSocketMessage> handler)
        {
            var current = Volatile.Read(ref _onMessage);
            while (true)
            {
                var combined = (Action<WebSocketMessage>)Delegate.Combine(current, handler);
                var observed = Interlocked.CompareExchange(ref _onMessage, combined, current);
                if (ReferenceEquals(observed, current))
                    return;
                current = observed;
            }
        }

        public void RemoveHandler(Action<WebSocketMessage> handler)
        {
            var current = Volatile.Read(ref _onMessage);
            while (true)
            {
                var remaining = (Action<WebSocketMessage>)Delegate.Remove(current, handler);
                var observed = Interlocked.CompareExchange(ref _onMessage, remaining, current);
                if (ReferenceEquals(observed, current))
                    return;
                current = observed;
            }
        }

        public ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct)
        {
            return ReceiveCoreAsync(ct, fromAsyncEnumerable: false);
        }

        /// <summary>
        /// The <c>ReceiveAllAsync</c> sequence. Its exclusivity flag is taken when an enumeration starts
        /// (<c>GetAsyncEnumerator</c>) and released when that enumerator is disposed, so a sequence that is never
        /// enumerated does not block <c>ReceiveAsync</c> (#1111). The owner validates its state first.
        /// </summary>
        public IAsyncEnumerable<WebSocketMessage> ReceiveAll(CancellationToken ct)
        {
            return new WebSocketAsyncEnumerable(
                token => ReceiveCoreAsync(token, fromAsyncEnumerable: true),
                AcquireReceiveAll,
                () => Interlocked.Exchange(ref _receiveAllInProgress, 0),
                ct);
        }

        private void AcquireReceiveAll()
        {
            if (Interlocked.CompareExchange(ref _receiveAllInProgress, 1, 0) != 0)
                throw new InvalidOperationException("Concurrent ReceiveAllAsync enumerations are not supported.");

            if (Volatile.Read(ref _receiveInProgress) != 0)
            {
                Interlocked.Exchange(ref _receiveAllInProgress, 0);
                throw new InvalidOperationException("ReceiveAllAsync cannot start while ReceiveAsync is in progress.");
            }
        }

        private async ValueTask<WebSocketMessage> ReceiveCoreAsync(CancellationToken ct, bool fromAsyncEnumerable)
        {
            _ensureCanReceive();

            if (!fromAsyncEnumerable && Volatile.Read(ref _receiveAllInProgress) != 0)
                throw new InvalidOperationException("ReceiveAsync cannot run while ReceiveAllAsync is active.");

            var queue = Volatile.Read(ref _queue);
            if (queue == null)
            {
                throw new InvalidOperationException(
                    "ReceiveAsync requires a connected client. Call ConnectAsync first.");
            }

            if (Interlocked.CompareExchange(ref _receiveInProgress, 1, 0) != 0)
                throw new InvalidOperationException("Concurrent ReceiveAsync calls are not supported.");

            Volatile.Write(ref _pulledQueue, queue);
            try
            {
                return await queue.DequeueAsync(ct).ConfigureAwait(false);
            }
            catch (AsyncQueueCompletedException ex)
            {
                throw CreateClosedException(ex);
            }
            finally
            {
                Interlocked.Exchange(ref _receiveInProgress, 0);
            }
        }

        /// <summary>
        /// ConnectionClosed for a receive on a completed queue. The close code and reason come from the error the
        /// queue was completed with (the connection's terminal <see cref="WebSocketException"/>), else from the
        /// owner's close status, so both clients report the peer's close code to a pull consumer.
        /// </summary>
        private WebSocketException CreateClosedException(AsyncQueueCompletedException ex)
        {
            WebSocketCloseCode? code = null;
            string reason = null;

            if (ex.InnerException is WebSocketException terminal && terminal.CloseCode.HasValue)
            {
                code = terminal.CloseCode;
                reason = terminal.CloseReason;
            }
            else if (_closeStatusFallback != null)
            {
                var status = _closeStatusFallback();
                code = status?.Code;
                reason = status?.Reason;
            }

            return new WebSocketException(
                WebSocketError.ConnectionClosed,
                "WebSocket connection is closed.",
                ex,
                code,
                reason);
        }

        /// <summary>
        /// Moves messages from <paramref name="receiveAsync"/> into <paramref name="queue"/> until the source ends or
        /// <paramref name="ct"/> is canceled, and returns the error that ended it (null when canceled). It never
        /// throws. Pull-only consumers get every message (lossless, the puller drives backpressure); with
        /// <c>OnMessage</c> handlers subscribed the pump never waits on the queue (#78): the handlers get a detached
        /// copy and the queue keeps the newest messages (drop-oldest), or, with
        /// <paramref name="deliverPooledMessages"/>, see <see cref="DeliverPooled"/>.
        /// </summary>
        /// <param name="receiveAsync">The connection-side source; one delegate per connection.</param>
        /// <param name="queue">The queue this pump feeds (the one created for this connection or session, #208).</param>
        /// <param name="deliverPooledMessages"><see cref="WebSocketConnectionOptions.DeliverPooledMessages"/> of this connection or session.</param>
        /// <param name="onMessageReceived">Runs after each received message; may be null.</param>
        /// <param name="ct">Stops the pump (close, dispose, reconnect).</param>
        /// <param name="onPullWait">
        /// Runs with true before the pump waits for room in a full pull queue and with false when that wait ends
        /// (also on cancellation or failure); may be null.
        /// </param>
        public async Task<WebSocketException> PumpAsync(
            Func<CancellationToken, ValueTask<WebSocketMessage>> receiveAsync,
            BoundedAsyncQueue<WebSocketMessage> queue,
            bool deliverPooledMessages,
            Action onMessageReceived,
            CancellationToken ct,
            Action<bool> onPullWait = null)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var message = await receiveAsync(ct).ConfigureAwait(false);
                    onMessageReceived?.Invoke();

                    var messageHandler = Volatile.Read(ref _onMessage);
                    if (messageHandler == null)
                    {
                        try
                        {
                            if (!queue.TryEnqueue(message))
                            {
                                onPullWait?.Invoke(true);
                                try
                                {
                                    await queue.EnqueueAsync(message, ct).ConfigureAwait(false);
                                }
                                finally
                                {
                                    onPullWait?.Invoke(false);
                                }
                            }
                        }
                        catch
                        {
                            message.Dispose();
                            throw;
                        }

                        continue;
                    }

                    if (deliverPooledMessages)
                    {
                        DeliverPooled(queue, messageHandler, message);
                        continue;
                    }

                    // The copy is taken before the original is published to a puller that may dispose it.
                    var detachedCopy = PublishDroppingOldest(queue, message);
                    RaiseMessage(messageHandler, detachedCopy);
                }

                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (AsyncQueueCompletedException ex)
            {
                return new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "WebSocket receive queue is completed.",
                    ex);
            }
            catch (WebSocketException ex)
            {
                return ex;
            }
            catch (Exception ex)
            {
                return new WebSocketException(
                    WebSocketError.ReceiveFailed,
                    "WebSocket receive loop failed.",
                    ex);
            }
        }

        /// <summary>
        /// Takes the detached copy for <c>OnMessage</c>, then hands the pooled original to the pull queue
        /// without waiting (drop-oldest). Every path disposes the original or the dropped message once.
        /// </summary>
        internal static WebSocketMessage PublishDroppingOldest(
            BoundedAsyncQueue<WebSocketMessage> queue,
            WebSocketMessage message)
        {
            WebSocketMessage detachedCopy;
            try
            {
                detachedCopy = WebSocketMessage.CreateDetachedCopy(message);
                queue.EnqueueDropOldest(message, DisposeDroppedMessage);
            }
            catch
            {
                message.Dispose();
                throw;
            }

            return detachedCopy;
        }

        /// <summary>
        /// Raises <c>OnMessage</c> with <paramref name="message"/> itself and disposes it once the handlers returned or
        /// threw (#1112). The queue gets nothing until a pull consumer read from it, then a detached copy of each
        /// message without waiting (drop-oldest).
        /// </summary>
        private void DeliverPooled(
            BoundedAsyncQueue<WebSocketMessage> queue,
            Action<WebSocketMessage> messageHandler,
            WebSocketMessage message)
        {
            try
            {
                if (ReferenceEquals(Volatile.Read(ref _pulledQueue), queue))
                    queue.EnqueueDropOldest(WebSocketMessage.CreateDetachedCopy(message), DisposeDroppedMessage);

                message.IsReleasedAfterHandlers = true;
                RaiseMessage(messageHandler, message);
            }
            finally
            {
                message.Dispose();
            }
        }

        private void RaiseMessage(Action<WebSocketMessage> messageHandler, WebSocketMessage message)
        {
            try
            {
                messageHandler(message);
            }
            catch (Exception ex)
            {
                _raiseError(new WebSocketException(
                    WebSocketError.ReceiveFailed,
                    "WebSocket OnMessage callback failed.",
                    ex));
            }
        }

        private static void DisposeMessage(WebSocketMessage message)
        {
            message?.Dispose();
        }
    }
}
