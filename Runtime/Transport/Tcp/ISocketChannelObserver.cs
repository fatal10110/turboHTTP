using System.Net.Sockets;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// Watches the internal steps of a <see cref="SaeaSocketChannel"/> or a <see cref="PollSelectSocketChannel"/>,
    /// so a test can act (dispose, cancel, block) at an exact point of an operation. Passed through
    /// <see cref="SocketChannelOptions.Observer"/>; null in production, where every call site is one null check.
    /// </summary>
    /// <remarks>
    /// Calls run inline on the thread the member names, so an implementation must be thread-safe. Each channel
    /// calls only the members of its section and of the shared one.
    /// </remarks>
    internal interface ISocketChannelObserver
    {
        // ── Both channels ─────────────────────────────────────────────────────

        /// <summary>
        /// Right before the cancellation callback is registered: a token cancelled here makes the
        /// registration dispose the channel inline (#170).
        /// </summary>
        void BeforeRegister();

        // ── SaeaSocketChannel ─────────────────────────────────────────────────

        /// <summary>
        /// An operation set its in-flight flag and has not armed its completion source yet (for a send,
        /// before every chunk) (#384).
        /// </summary>
        void Activated();

        /// <summary>
        /// On the completing thread: a pending receive ended, with its socket error, and the channel has not
        /// marked it as ended. On the shutdown-first path the socket cannot be closed until this returned, so
        /// the descriptor's state can be checked at the exact moment the receive ended (#410).
        /// </summary>
        void ReceiveEnded(SocketError error);

        /// <summary>
        /// On the completing thread: the channel recorded that a pending receive's OS completion arrived and
        /// has not resolved the caller. A dispose from here leaves the result to the completion, so its
        /// socket error stays the cause (#415).
        /// </summary>
        void ReceiveCompletionMarked(SocketError error);

        /// <summary>
        /// On the completing thread: a receive ended with a result and its bytes are about to move into the
        /// caller's memory (#847). A direct receive has not checked yet that its socket is readable: when it is
        /// not, the receive continues and this is called once more for the operation that ends it (#2013).
        /// </summary>
        void BeforeReceiveCopy();

        /// <summary>The send counterpart of <see cref="ReceiveEnded"/> (#384).</summary>
        void SendEnded(SocketError error);

        /// <summary>
        /// On the completing thread: a send chunk ended with a result and the channel has not checked the
        /// caller's token (#1526).
        /// </summary>
        void SendResult();

        // ── PollSelectSocketChannel ───────────────────────────────────────────

        /// <summary>
        /// On the caller's thread: an operation was queued as pending and the channel has not checked for a
        /// racing dispose (#839).
        /// </summary>
        void BeforePublish();

        /// <summary>
        /// Right before each native receive: on the caller's thread for the inline attempt, on the poll
        /// thread for a queued receive it took for servicing (#838).
        /// </summary>
        void ReceiveServicing();

        /// <summary>
        /// On the poll thread: a queued receive read its bytes from the socket and is not completed yet (#839).
        /// </summary>
        void ReceiveServiced();

        /// <summary>As <see cref="SendFailing"/>, for a receive.</summary>
        void ReceiveFailing();

        /// <summary>
        /// On the poll thread: it took a queued send for servicing and is about to read the caller's memory (#1466).
        /// </summary>
        void SendServicing();

        /// <summary>As <see cref="ReceiveServiced"/>, once a queued send wrote its last byte.</summary>
        void SendServiced();

        /// <summary>
        /// A send failed and the failure has not completed it (#415): on the caller's thread for the inline
        /// attempt, on the poll thread for a queued send.
        /// </summary>
        void SendFailing();

        /// <summary>
        /// On the poll thread: it left its loop and is about to close the socket (#846, #840).
        /// </summary>
        void BeforeClose();
    }
}
