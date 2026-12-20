using System;
using System.IO;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Result of a TLS handshake, including the secured stream and negotiation metadata.
    /// </summary>
    public sealed class TlsResult
    {
        /// <summary>
        /// The TLS-secured stream. Use this for all subsequent communication.
        /// DO NOT use the original innerStream passed to WrapAsync.
        /// </summary>
        /// <remarks>
        /// End of stream is a clean TLS closure only if the stream can tell (RFC 8446 section 6.1).
        /// The BouncyCastle provider's stream fails a read that ends without close_notify; the
        /// SslStream provider's stream reports a close after a complete record as a normal end of
        /// stream either way, so a response body delimited only by connection close (RFC 9112
        /// section 9.8) cannot be verified as complete over it (#926).
        /// </remarks>
        public Stream SecureStream { get; }

        /// <summary>
        /// The ALPN protocol negotiated during the handshake.
        /// Common values: "h2" (HTTP/2), "http/1.1" (HTTP/1.1), or null (no ALPN).
        /// </summary>
        /// <remarks>
        /// null means:
        ///  - ALPN was not requested (empty alpnProtocols array), OR
        ///  - Server doesn't support ALPN extension, OR
        ///  - No common protocol was found between client and server
        /// </remarks>
        public string NegotiatedAlpn { get; }

        /// <summary>
        /// TLS protocol version negotiated.
        /// Common values: "1.2", "1.3"
        /// </summary>
        public string TlsVersion { get; }

        /// <summary>
        /// The negotiated cipher suite as the provider reports it, for diagnostics and logging only;
        /// null when the provider does not expose it. Not an IANA suite name.
        /// </summary>
        /// <remarks>
        /// The built-in providers fill it as follows (#936):
        /// <list type="bullet">
        /// <item><description>BouncyCastle: the IANA code point as <c>0x</c> plus four uppercase hex
        /// digits, for example <c>"0x1301"</c> for TLS_AES_128_GCM_SHA256 (RFC 8446 appendix B.4).</description></item>
        /// <item><description>SslStream: always null (.NET Standard 2.1 exposes no negotiated suite).</description></item>
        /// </list>
        /// A custom <see cref="ITlsProvider"/> passes whatever it chose to the constructor. Nothing in
        /// TurboHTTP reads the value, and the connection diagnostics do not carry it.
        /// </remarks>
        public string CipherSuite { get; }

        /// <summary>
        /// Name of the TLS provider that performed the handshake.
        /// Examples: "SslStream", "BouncyCastle"
        /// </summary>
        public string ProviderName { get; }

        /// <summary>Creates a handshake result. <paramref name="negotiatedAlpn"/> may be null.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="secureStream"/> or <paramref name="tlsVersion"/> is null.</exception>
        public TlsResult(
            Stream secureStream,
            string negotiatedAlpn,
            string tlsVersion,
            string cipherSuite = null,
            string providerName = null)
        {
            SecureStream = secureStream ?? throw new ArgumentNullException(nameof(secureStream));
            NegotiatedAlpn = negotiatedAlpn;  // null is valid
            TlsVersion = tlsVersion ?? throw new ArgumentNullException(nameof(tlsVersion));
            CipherSuite = cipherSuite;
            ProviderName = providerName ?? "Unknown";
        }
    }
}
