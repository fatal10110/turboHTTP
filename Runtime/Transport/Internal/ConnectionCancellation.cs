using System;
using System.Net.Sockets;
using System.Threading;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// Ends the socket I/O of a leased connection when a request is cancelled, shared by the HTTP/1.1
    /// dispatch and the proxy CONNECT setup (#826).
    /// </summary>
    internal static class ConnectionCancellation
    {
        /// <summary>
        /// Shuts the socket down and disposes the connection when <paramref name="ct"/> fires. Mono and
        /// IL2CPP <see cref="System.Net.Sockets.NetworkStream"/> ignore the token once a read is pending,
        /// so a peer that accepts and never writes would otherwise hold the request, the lease and the
        /// per-host and global permits past the request timeout (#162). The shutdown ends the pending
        /// read and tells the peer at once; the socket handle itself belongs to the base stream, which
        /// releases it only after that read ended (#384), so this never disposes the socket directly.
        /// The caller disposes the registration before the connection is pooled or handed to a response
        /// body source.
        /// </summary>
        internal static CancellationTokenRegistration RegisterDisposeOnCancel(
            PooledConnection connection,
            CancellationToken ct)
        {
            if (!ct.CanBeCanceled)
                return default;

            return ct.Register(static state => Close((PooledConnection)state), connection);
        }

        /// <summary>
        /// What <see cref="RegisterDisposeOnCancel"/> does when the token fires. Also the callback of
        /// <see cref="Http1.BufferedStreamReader.CloseOnCancel"/>, which the HTTP/1.1 exchange uses instead.
        /// </summary>
        internal static void Close(PooledConnection connection)
        {
            try { connection.Socket?.Shutdown(SocketShutdown.Both); } catch { /* not connected or already closed */ }
            try { connection.Dispose(); } catch { /* best effort */ }
        }

        /// <summary>
        /// A read or write that fails after <see cref="RegisterDisposeOnCancel"/> tore the connection
        /// down surfaces as ObjectDisposedException, IOException or a platform-specific error; it is
        /// a cancellation, which the dispatch catch ladder maps to Timeout or OperationCanceled.
        /// </summary>
        internal static bool IsFailureFromCancellation(Exception ex, CancellationToken ct)
        {
            return ct.IsCancellationRequested && !(ex is OperationCanceledException);
        }
    }
}
