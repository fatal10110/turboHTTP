using System;
using System.Threading;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>How token cancellation ends an operation of an <see cref="ISocketChannel"/>, the same in every mode.</summary>
    internal static class SocketChannelCancellation
    {
        /// <summary>
        /// Makes <paramref name="ct"/> dispose <paramref name="channel"/> through the channel's own dispose order,
        /// never by closing the socket under a pending operation: a new socket could get the descriptor's number
        /// while the old operation is still registered for it (#384). A token that is already cancelled disposes
        /// the channel inline.
        /// </summary>
        internal static CancellationTokenRegistration DisposeOnCancel(ISocketChannel channel, CancellationToken ct) =>
            ct.Register(static state => ((ISocketChannel)state).BeginDispose(), channel);

        /// <summary>
        /// Why an operation cannot start, or null. Cancellation wins over disposal: an already cancelled token
        /// surfaces as <see cref="OperationCanceledException"/> even when that cancellation disposed the channel
        /// (#170). The caller reads <paramref name="disposed"/> first, so a cancellation that disposed the channel
        /// is always seen here.
        /// </summary>
        internal static Exception Refusal(bool disposed, string channelName, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return new OperationCanceledException(ct);
            return disposed ? new ObjectDisposedException(channelName) : null;
        }

        /// <summary>
        /// True when an ended operation is reported as cancelled instead: once the token is cancelled its
        /// registration disposes the channel, so an abort (#170), another error (#415) and a result
        /// (<paramref name="failure"/> is null; #1526, #1616) all lost to it.
        /// </summary>
        internal static bool Wins(Exception failure, CancellationToken ct) =>
            ct.IsCancellationRequested && !(failure is OperationCanceledException oce && oce.CancellationToken == ct);

        /// <summary>The cancellation that won over <paramref name="cause"/> (null: over a result).</summary>
        internal static OperationCanceledException Cancelled(Exception cause, CancellationToken ct) =>
            new OperationCanceledException("Socket I/O was cancelled.", cause, ct);
    }
}
