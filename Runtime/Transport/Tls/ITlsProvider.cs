using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Abstraction over TLS implementation.
    /// Allows switching between SslStream and BouncyCastle without changing calling code.
    /// </summary>
    /// <remarks>
    /// <para>The HTTP transport resolves its provider from <see cref="TlsProviderSelector"/>; a custom
    /// implementation is accepted only by <c>WebSocketConnectionOptions.TlsProvider</c>.</para>
    /// <para><b>Validation duty of a custom provider (#919).</b> A custom implementation replaces
    /// the built-in providers for its connections, and with them every server check TurboHTTP
    /// would otherwise make; nothing in the WebSocket or transport layers re-checks the stream it
    /// returns. The provider alone is responsible for:</para>
    /// <list type="bullet">
    /// <item>Certificate path validation: the server's chain must build to a trust anchor the
    /// platform (or the application's own trust policy) accepts, with validity periods checked
    /// (RFC 5280). A provider must never accept a certificate the platform would reject.</item>
    /// <item>Host-name validation of the leaf against <c>host</c> from its subjectAltName dNSName
    /// and iPAddress entries, never the subject CN (RFC 9525 section 6, RFC 6125).</item>
    /// <item>A protocol floor of TLS 1.2: a handshake that negotiates an older version fails
    /// (RFC 8996).</item>
    /// <item>A bounded handshake: it honors the <c>ct</c> passed to <see cref="WrapAsync"/> (the
    /// WebSocket client cancels it when <c>WebSocketConnectionOptions.HandshakeTimeout</c>
    /// expires), returning or failing as soon as it fires even when the peer stalls and a pending
    /// read ignores the token, as the built-in providers do (the BouncyCastle provider also caps the
    /// whole handshake at 30 s on its own).</item>
    /// </list>
    /// <para>A provider that skips any of these (for example an accept-all test provider) leaves
    /// its connections unauthenticated. The built-in providers can only be selected
    /// (<c>TlsBackend</c>), never relaxed: there is no option that disables or loosens their
    /// certificate, host-name or version checks, and a custom provider is not a supported way to
    /// add trust exceptions or pinning (#117).</para>
    /// <para><b>Ownership of the inner stream (#933).</b> <see cref="WrapAsync"/> takes ownership of
    /// <c>innerStream</c> when it is called. On success the returned <see cref="TlsResult.SecureStream"/>
    /// owns it: disposing the secure stream disposes the inner stream. On any failure (argument
    /// validation, cancellation, timeout, handshake failure) the provider disposes the inner stream
    /// before the call throws or its task faults. Callers dispose it on failure as well (stream
    /// disposal is idempotent), so a provider written before this rule cannot leak the socket.</para>
    /// <para><b>Failures (#906).</b> A handshake that cannot succeed when repeated throws
    /// <see cref="TlsHandshakeException"/> with its <see cref="TlsFailureCategory"/>; only
    /// <see cref="TlsFailureCategory.Certificate"/> is reported as a certificate error.</para>
    /// </remarks>
    public interface ITlsProvider
    {
        /// <summary>
        /// Wrap a raw TCP stream with TLS, performing the handshake.
        /// </summary>
        /// <param name="innerStream">
        /// Raw TCP connection stream. The provider owns it from this call on and disposes it on
        /// failure (see the interface remarks).
        /// </param>
        /// <param name="host">Server hostname for SNI and certificate validation</param>
        /// <param name="alpnProtocols">
        /// ALPN protocols to negotiate in order of preference.
        /// Examples: ["h2", "http/1.1"] or ["http/1.1"]
        /// Empty array = no ALPN negotiation.
        /// </param>
        /// <param name="ct">Cancellation token for the handshake operation</param>
        /// <returns>TLS-wrapped stream with negotiation results</returns>
        /// <exception cref="TlsHandshakeException">
        /// The handshake failed for a reason that repeating it does not change: a rejected certificate,
        /// a failed negotiation, a missing platform capability or a configuration error
        /// (<see cref="TlsHandshakeException.Category"/>). A plain
        /// <see cref="System.Security.Authentication.AuthenticationException"/> from a third-party
        /// provider is treated as a certificate failure.
        /// </exception>
        /// <exception cref="IOException">Network error during handshake (transient)</exception>
        /// <exception cref="OperationCanceledException">
        /// Handshake was cancelled via cancellation token
        /// </exception>
        Task<TlsResult> WrapAsync(
            Stream innerStream,
            string host,
            string[] alpnProtocols,
            CancellationToken ct);

        /// <summary>
        /// Check if this provider supports ALPN negotiation on the current platform.
        /// </summary>
        /// <remarks>
        /// SslStream reports false on Unity's runtimes (Editor and players), which cannot negotiate
        /// ALPN through it, and wherever the ALPN options cannot be built. BouncyCastle always
        /// returns true.
        /// </remarks>
        bool IsAlpnSupported();

        /// <summary>
        /// Human-readable name of this TLS provider for diagnostics.
        /// Examples: "SslStream", "BouncyCastle"
        /// </summary>
        /// <remarks>
        /// Diagnostics only: TurboHTTP never identifies a provider by this name, so a custom provider
        /// that reports "SslStream" is not treated as the platform provider.
        /// </remarks>
        string ProviderName { get; }
    }
}
