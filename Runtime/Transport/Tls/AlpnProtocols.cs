namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Shared ALPN offer lists (RFC 7301 section 3.1), allocated once instead of per handshake
    /// (#175). The arrays are shared by every connection: callers and <see cref="ITlsProvider"/>
    /// implementations only read them and must never write to them.
    /// </summary>
    internal static class AlpnProtocols
    {
        /// <summary>
        /// The HTTP/2 over TLS protocol id (RFC 9113 section 3.2, RFC 7301 section 6). Every comparison
        /// of a negotiated protocol against HTTP/2 uses this constant, never a literal (#822).
        /// </summary>
        internal const string H2 = "h2";

        /// <summary>The HTTP/1.1 protocol id (RFC 7301 section 6).</summary>
        internal const string Http11 = "http/1.1";

        /// <summary>
        /// "h2" first, then "http/1.1": HTTP/2 is selected only through ALPN (RFC 9113 section 3.2)
        /// and HTTP/1.1 stays available when the server or runtime does not negotiate it.
        /// </summary>
        internal static readonly string[] H2AndHttp11 = { H2, Http11 };

        /// <summary>
        /// "http/1.1" only, so the server cannot select HTTP/2: every offer while <c>Http2Options.Enabled</c>
        /// is off and to an origin that answered HTTP_1_1_REQUIRED (#707), and the CONNECT tunnel offer
        /// while <c>Http2Options.EnableHttp2ThroughConnectTunnels</c> is off (#103).
        /// </summary>
        internal static readonly string[] Http11Only = { Http11 };
    }
}
