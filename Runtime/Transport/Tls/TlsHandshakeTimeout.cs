using System;
using System.IO;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// The bound of a whole TLS handshake, shared by every built-in provider (#142, #925) so the
    /// SslStream and BouncyCastle handshakes fail at the same deadline. It is independent of the
    /// connect timeout (which ends when the socket is connected) and of the request timeout, which
    /// still applies on top: the effective bound is the smaller one.
    /// </summary>
    internal static class TlsHandshakeTimeout
    {
        /// <summary>Default handshake bound, certificate evaluation included.</summary>
        internal const int DefaultMillis = 30000;

        /// <summary>
        /// The failure a provider throws at the deadline: a retryable <see cref="IOException"/> whose
        /// inner exception is a <see cref="TimeoutException"/>.
        /// </summary>
        internal static IOException Create(int timeoutMillis, Exception inner)
        {
            string message = "TLS handshake timed out after " + timeoutMillis + " ms.";
            return new IOException(message, new TimeoutException(message, inner));
        }
    }
}
