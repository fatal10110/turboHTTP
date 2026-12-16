namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// A TLS stream that can report peer input it already took off the socket but nobody has read
    /// yet (#1173): decrypted application data, or ciphertext of a record not complete yet. The
    /// connection pool asks it before keeping an HTTP/1.1 connection for reuse: once a
    /// self-delimited response is complete, any such bytes mean the peer sent data past it that the
    /// next request would parse as its response, so the connection state is unknown and it is
    /// closed instead (RFC 9112 Section 9.3). <c>Socket.Available</c> cannot see these bytes: they
    /// already left the kernel.
    /// </summary>
    /// <remarks>
    /// Implemented by the BouncyCastle stream, whose engine exposes its input queues.
    /// <see cref="System.Net.Security.SslStream"/> has no such API, and a probing read would block or
    /// consume data, so SslStream connections stay best effort: plaintext SslStream decrypted into
    /// its internal buffer is not detected before pooling.
    /// </remarks>
    internal interface ITlsBufferedInput
    {
        /// <summary>
        /// True when the stream holds peer input no read has returned yet. Non-blocking, no I/O;
        /// meant for a stream no read currently owns (a returned or idle connection).
        /// </summary>
        bool HasBufferedInput { get; }
    }
}
