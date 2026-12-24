using System;
using System.Security.Authentication;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// The one exception an <see cref="ITlsProvider"/> throws for a TLS handshake that cannot
    /// succeed when repeated (#906). <see cref="Category"/> says why; the message carries the
    /// detail (for a fatal alert: its description, direction and the reason the sender gave).
    /// </summary>
    /// <remarks>
    /// Transient failures (a reset connection, internal_error, the handshake deadline) are
    /// <see cref="System.IO.IOException"/>, and cancellation is <see cref="OperationCanceledException"/>.
    /// It derives from <see cref="AuthenticationException"/> so code that catches the handshake
    /// failure of <c>SslStream</c> keeps working. The HTTP transport maps
    /// <see cref="TlsFailureCategory.Certificate"/> to <c>UHttpErrorType.CertificateError</c>,
    /// <see cref="TlsFailureCategory.Configuration"/> to <c>InvalidRequest</c> and the other
    /// categories to <c>TlsError</c>, all non-retryable, with this message as <c>UHttpError.Message</c>.
    /// </remarks>
    public sealed class TlsHandshakeException : AuthenticationException
    {
        /// <summary>Creates a handshake failure of the given category.</summary>
        /// <param name="category">Why the handshake failed.</param>
        /// <param name="message">The detail text, including the reason the TLS stack reported.</param>
        /// <param name="innerException">The exception of the TLS stack, if any.</param>
        public TlsHandshakeException(TlsFailureCategory category, string message, Exception innerException = null)
            : base(message, innerException)
        {
            Category = category;
        }

        /// <summary>Why the handshake failed.</summary>
        public TlsFailureCategory Category { get; }
    }
}
