using System;
using System.Threading;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// The connection-level receive window (RFC 9113 Section 6.9): how much DATA the peer may still send, how
    /// much received DATA the bodies still buffer, and when a connection WINDOW_UPDATE is due. Stream-level
    /// windows are not here: they live on <see cref="Http2Stream"/>, and their credit is counted under the lock
    /// of the control-frame queue.
    /// The read loop checks and debits the window; body consumers on any thread free buffered bytes; either may
    /// credit the window. The owner of every field is stated at the field. It never writes: a due frame goes to
    /// <see cref="IHost"/>, and the caller starts the write.
    /// </summary>
    internal sealed class Http2ReceiveWindow
    {
        /// <summary>What the window needs from its connection.</summary>
        internal interface IHost
        {
            /// <summary>
            /// Queues a connection WINDOW_UPDATE without writing it, called under the window's update gate. False
            /// when the connection is closing and nothing was queued; throws <see cref="Http2ProtocolException"/>
            /// (ENHANCE_YOUR_CALM) when the control-frame queue is full.
            /// </summary>
            bool EnqueueConnectionWindowUpdate(int increment);
        }

        /// <summary>
        /// Floor of the window target (#679): the window the connection tops itself up to is derived from
        /// InitialWindowSize and MaxConnectionBufferedBytes, never below this unless the connection buffer is
        /// smaller.
        /// </summary>
        internal const int DefaultTargetBytes = 1024 * 1024;

        // Set once in the constructor.
        private readonly IHost _host;
        private readonly int _target;
        private readonly int _maxBufferedBytes;

        // Serializes the WINDOW_UPDATE decision (window check, credit, enqueue). Held only for synchronous work,
        // never across an await. Lock order: this gate, then the control-frame queue's lock.
        private readonly object _updateGate = new object();

        // Interlocked only: the read loop debits it without the gate, a credit is added under the gate.
        private int _available = Http2Constants.DefaultInitialWindowSize;

        // Interlocked only (a long: 32-bit IL2CPP): raised by the read loop, lowered by body consumers.
        private long _connectionBufferedBytes;

        internal Http2ReceiveWindow(int initialStreamWindowSize, int maxBufferedBytes, IHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _maxBufferedBytes = maxBufferedBytes;
            _target = DeriveTarget(initialStreamWindowSize, maxBufferedBytes);
        }

        /// <summary>The window the connection tops itself up to (#679).</summary>
        internal int Target => _target;

        /// <summary>No credit is granted while the bodies buffer more than this.</summary>
        internal int MaxBufferedBytes => _maxBufferedBytes;

        /// <summary>The DATA the peer may still send, padding included.</summary>
        internal int Available => Interlocked.CompareExchange(ref _available, 0, 0);

        /// <summary>Flow-controlled bytes the response bodies hold and have not consumed.</summary>
        internal long BufferedBytes => Interlocked.Read(ref _connectionBufferedBytes);

        /// <summary>
        /// The window target (#679): max(65535, min(maxBufferedBytes, max(1 MiB, initialStreamWindowSize))). It
        /// is at least the protocol's initial window (RFC 9113 Section 6.9.2), grows with the stream window so
        /// one stream can use its whole window, and never exceeds the connection buffer budget.
        /// </summary>
        private static int DeriveTarget(int initialStreamWindowSize, int maxBufferedBytes) =>
            Math.Max(
                Http2Constants.DefaultInitialWindowSize,
                Math.Min(maxBufferedBytes, Math.Max(DefaultTargetBytes, initialStreamWindowSize)));

        /// <summary>
        /// Connection setup, before the read loop starts: the credit that raises the window from the protocol's
        /// 65535 to its target, 0 when the target is no larger. The caller writes it as one WINDOW_UPDATE right
        /// after SETTINGS, which changes stream windows only (RFC 9113 Section 6.9.2), so the first response is
        /// not held at 65535 bytes for a round trip (#406). It is counted here, before the frame is written.
        /// </summary>
        internal int TakeInitialCredit()
        {
            int increment = _target - Http2Constants.DefaultInitialWindowSize;
            Interlocked.Add(ref _available, increment);
            return increment;
        }

        /// <summary>
        /// Read loop: counts a received DATA frame, with its padding, against the window (RFC 9113 Section 6.1).
        /// The caller checked it against <see cref="Available"/>; only credit can arrive in between.
        /// </summary>
        internal void Debit(int flowControlledBytes) => Interlocked.Add(ref _available, -flowControlledBytes);

        /// <summary>A response body buffered a DATA frame. Counts flow-controlled bytes, not payload bytes.</summary>
        internal void OnBuffered(int flowControlledBytes) => Interlocked.Add(ref _connectionBufferedBytes, flowControlledBytes);

        /// <summary>A response body consumed or dropped bytes it had buffered; an update may be due now.</summary>
        internal void OnFreed(int flowControlledBytes) => Interlocked.Add(ref _connectionBufferedBytes, -flowControlledBytes);

        /// <summary>
        /// Queues a connection WINDOW_UPDATE once the window fell below half its target and the buffered bytes
        /// are within <see cref="MaxBufferedBytes"/>. Never waits (#686). The credit is applied before the frame
        /// is queued (RFC 9113 Section 6.9: once it is on the wire the read loop must already count the DATA it
        /// allows); a queued frame is dropped only when the connection fails, which never uses the window again.
        /// Returns true when a frame was queued: the caller starts the drain, outside the gate, because a drain
        /// may write synchronously.
        /// </summary>
        internal bool TryQueueUpdate()
        {
            if (!IsUpdateDue())
                return false;

            lock (_updateGate)
            {
                int currentWindow = Available;
                if (currentWindow >= _target / 2)
                    return false;

                // The read loop can continue decrementing the receive window between the optimistic
                // read above and this serialized update. That may slightly over-advertise capacity,
                // but aggregate buffering remains bounded by MaxBufferedBytes and the gate
                // prevents overlapping WINDOW_UPDATE decisions from compounding the race.
                if (BufferedBytes > _maxBufferedBytes)
                    return false;

                int increment = _target - currentWindow;
                if (increment <= 0)
                    return false;

                Interlocked.Add(ref _available, increment);
                return _host.EnqueueConnectionWindowUpdate(increment);
            }
        }

        /// <summary>True when an update is due but the buffered bytes hold it back: soon no stream receives DATA.</summary>
        internal bool IsCreditWithheld => Available < _target / 2 && BufferedBytes > _maxBufferedBytes;

        private bool IsUpdateDue() => Available < _target / 2 && BufferedBytes <= _maxBufferedBytes;
    }
}
