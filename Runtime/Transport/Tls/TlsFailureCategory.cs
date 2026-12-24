namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// What a failed TLS handshake reports, carried by <see cref="TlsHandshakeException.Category"/>.
    /// The transport maps it to a <c>UHttpErrorType</c>: only <see cref="Certificate"/> is a
    /// <c>CertificateError</c>, <see cref="Negotiation"/> and <see cref="PlatformCapability"/> are
    /// <c>TlsError</c> and <see cref="Configuration"/> is <c>InvalidRequest</c>. No category is retryable
    /// (the same handshake gets the same answer).
    /// </summary>
    public enum TlsFailureCategory
    {
        /// <summary>
        /// The server certificate (or the client certificate the server asked for) was rejected: a
        /// verifier, host-name (RFC 6125), validity or trust verdict, or a certificate alert.
        /// </summary>
        Certificate = 0,

        /// <summary>
        /// Client and server could not agree on the handshake: protocol version below TLS 1.2
        /// (RFC 8996), no common cipher suite or group, no common application protocol (RFC 7301),
        /// a malformed or unexpected handshake message, or a cryptographic check of the handshake.
        /// </summary>
        Negotiation = 1,

        /// <summary>
        /// The runtime cannot run this handshake: the TLS API, its metadata (stripping) or its AOT
        /// code is missing, or a required capability such as ALPN is unavailable.
        /// </summary>
        PlatformCapability = 2,

        /// <summary>
        /// The client configuration selects a TLS backend that is not available in this build
        /// (for example <c>TlsBackend.BouncyCastle</c> without its scripting define).
        /// </summary>
        Configuration = 3
    }
}
