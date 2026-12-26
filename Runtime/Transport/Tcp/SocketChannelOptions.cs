using System;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// How one socket is closed: the close order and the bounds of each wait. Passed to the constructor of
    /// <see cref="SaeaSocketChannel"/>, <see cref="PollSelectSocketChannel"/>, <see cref="SocketHandleHold"/> and
    /// <see cref="HoldingNetworkStream"/>. Immutable, so nothing can change the order of a socket that is
    /// already open or of any other socket (#844). Production always uses <see cref="Default"/>.
    /// </summary>
    internal sealed class SocketChannelOptions
    {
        private static readonly TimeSpan s_defaultHoldTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The platform's close order and the production bounds, without an observer.</summary>
        internal static readonly SocketChannelOptions Default = new SocketChannelOptions();

        /// <summary>An omitted argument keeps the value of <see cref="Default"/>.</summary>
        internal SocketChannelOptions(
            bool? shutdownBeforeClose = null,
            TimeSpan? holdTimeout = null,
            int disposeDrainTimeoutMs = SaeaSocketChannel.DisposeDrainTimeoutMs,
            int disposeJoinTimeoutMs = PollSelectSocketChannel.DisposeJoinTimeoutMs,
            ISocketChannelObserver observer = null)
        {
            ShutdownBeforeClose = shutdownBeforeClose ?? !SaeaPlatformDetection.CloseAbortsPendingIo;
            HoldTimeout = holdTimeout ?? s_defaultHoldTimeout;
            DisposeDrainTimeoutMs = disposeDrainTimeoutMs;
            DisposeJoinTimeoutMs = disposeJoinTimeoutMs;
            Observer = observer;
        }

        /// <summary>
        /// True on the selector platforms (kqueue/epoll), where a shutdown ends a pending receive and IL2CPP's
        /// selector keys jobs by descriptor: the socket is shut down and its descriptor held until every
        /// pending operation ended, or until <see cref="HoldTimeout"/> (#384). False on Windows, where the
        /// shutdown does not end the receive: the close comes first and aborts it (#405, #843). Decided by
        /// <see cref="SaeaPlatformDetection.CloseAbortsPendingIo"/>. The PollSelect channel does not use it.
        /// </summary>
        internal bool ShutdownBeforeClose { get; }

        /// <summary>
        /// With <see cref="ShutdownBeforeClose"/>: how long a closed socket's descriptor is held for an
        /// operation that never ends. Longer than
        /// <see cref="TurboHTTP.Core.Internal.AbandonedSocketIo.SettleTimeout"/> (the gate on new sockets),
        /// because releasing the handle is what lets the descriptor number be reused.
        /// </summary>
        internal TimeSpan HoldTimeout { get; }

        /// <summary>
        /// Without <see cref="ShutdownBeforeClose"/>: how long the SAEA channel waits for an in-flight
        /// completion after it closed the socket before it gives its buffers up (#168).
        /// </summary>
        internal int DisposeDrainTimeoutMs { get; }

        /// <summary>How long the PollSelect channel's dispose waits for its poll thread to exit (#840).</summary>
        internal int DisposeJoinTimeoutMs { get; }

        /// <summary>Null in production: tests watch the steps of the SAEA and PollSelect channels through it.</summary>
        internal ISocketChannelObserver Observer { get; }
    }
}
