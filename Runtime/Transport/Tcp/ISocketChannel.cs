using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Tcp
{
    /// <summary>
    /// A connected socket with its own I/O mechanism: <see cref="SaeaSocketChannel"/> or
    /// <see cref="PollSelectSocketChannel"/>. The channel owns the socket. <see cref="SocketChannelStream"/>
    /// makes it a <see cref="System.IO.Stream"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// At most one receive and one send run at a time, each until its task was awaited. An operation that cannot
    /// start (cancelled, disposed, or a second one in its direction) either throws from the call or fails the
    /// returned task, so a caller awaits the call itself and handles both alike.
    /// </para>
    /// <para>
    /// Cancelling an operation's token disposes the channel: a byte stream has no defined position after an
    /// abandoned operation. <see cref="SocketChannelCancellation"/> is the one place that does it.
    /// </para>
    /// </remarks>
    internal interface ISocketChannel : IDisposable
    {
        /// <summary>
        /// Receives up to <paramref name="buffer"/>'s length and returns the number of bytes, or 0 on graceful
        /// close. The caller leaves the memory alone until the task completes.
        /// </summary>
        ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct);

        /// <summary>Sends all of <paramref name="data"/>.</summary>
        ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

        /// <summary>
        /// Starts <see cref="IDisposable.Dispose"/> and never blocks, so a token callback can run it. The socket
        /// is shut down now and closed once no operation uses its descriptor (#384); only where a shutdown does
        /// not end a pending operation (SAEA on Windows) is it closed at once.
        /// </summary>
        void BeginDispose();
    }
}
