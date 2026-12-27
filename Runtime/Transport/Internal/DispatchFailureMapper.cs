using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Transport.Internal
{
    /// <summary>
    /// Maps the failure of one dispatch attempt, and a classified TLS handshake failure, to the error model
    /// (<see cref="UHttpException"/> with a <see cref="UHttpErrorType"/>). Stateless.
    /// </summary>
    internal static class DispatchFailureMapper
    {
        /// <summary>
        /// Maps a failure of one dispatch attempt to the error model: the caller's cancellation is an
        /// <see cref="OperationCanceledException"/>, the request deadline (<paramref name="timeoutCts"/>
        /// without the caller's token) a <see cref="UHttpErrorType.Timeout"/>, anything else a
        /// <see cref="UHttpException"/>. An exception already mapped by the pool, TLS or HTTP/2 layer
        /// (including <see cref="Http2RetryableRequestException"/>) is returned as is, never re-wrapped;
        /// a handler fault keeps its <see cref="HandlerCallbackException"/> type, which
        /// RawSocketTransport.DispatchAsync unwraps without reporting it to the handler again (#668). When
        /// <paramref name="transportDisposed"/> (the transport lifetime, linked into <paramref name="timeoutCts"/>, was cancelled by Dispose)
        /// and the caller did not cancel, a cancellation or I/O failure is a
        /// <see cref="UHttpErrorType.NetworkError"/>, never a timeout (#858).
        /// </summary>
        internal static Exception MapDispatchAttemptFailure(
            Exception ex,
            UHttpRequest request,
            RequestContext context,
            CancellationTokenSource timeoutCts,
            CancellationToken cancellationToken,
            bool transportDisposed = false)
        {
            bool callerCanceled = cancellationToken.IsCancellationRequested;
            bool disposed = transportDisposed && !callerCanceled;
            bool timedOut = timeoutCts.IsCancellationRequested && !callerCanceled && !disposed;
            // A timeout an inner layer derived from the cancelled dispatch token is the dispose too.
            if (disposed &&
                !(ex is HandlerCallbackException) &&
                (!(ex is UHttpException inner) || inner.HttpError?.Type == UHttpErrorType.Timeout))
            {
                return TransportFailure.TransportDisposed(ex);
            }

            switch (ex)
            {
                // UHttpException first: pool/TLS-thrown exceptions are already mapped (see the error
                // model in overview.md); only a network error caused by the deadline or the caller's
                // cancellation is reclassified.
                case UHttpException mapped:
                    if (mapped.HttpError != null && mapped.HttpError.Type == UHttpErrorType.NetworkError)
                    {
                        if (timedOut)
                            return RequestTimeoutError.Create(context.GetEffectiveTimeout(request), mapped);
                        if (callerCanceled)
                            return new OperationCanceledException("Request was cancelled", mapped, cancellationToken);
                    }

                    return mapped;
                case HandlerCallbackException handlerFault:
                    // Kept as is (#668): DispatchAsync rethrows the handler's own exception and records
                    // RequestFailed once, without a second OnResponseError. Not a retryable marker.
                    return handlerFault;
                case OperationCanceledException _ when !timedOut && !callerCanceled:
                    // Neither the caller nor the deadline cancelled: a library-internal cancellation (a
                    // connection or stream torn down) is a network failure, never an
                    // OperationCanceledException the caller did not ask for (#409).
                    return TransportFailure.NetworkError(ex);
                case OperationCanceledException _:
                case IOException _ when timedOut || callerCanceled:
                case SocketException _ when timedOut || callerCanceled:
                // A body stream that reports the caller's cancellation or the deadline as an I/O
                // fault is the cancellation or the timeout, not a caller fault (#669).
                case Http11RequestException _ when (timedOut || callerCanceled) &&
                    (ex.InnerException is IOException || ex.InnerException is SocketException):
                    return timedOut
                        ? RequestTimeoutError.Create(context.GetEffectiveTimeout(request))
                        : new OperationCanceledException("Request was cancelled", cancellationToken);
                case TlsHandshakeException tls:
                    // A classified handshake failure (#906): only a certificate verdict is a
                    // CertificateError; none is retryable, and the message carries the detail.
                    return new UHttpException(new UHttpError(MapTlsFailure(tls.Category), tls.Message, tls));
                case AuthenticationException authentication:
                    // An unclassified AuthenticationException (a third-party provider): the
                    // historical certificate verdict.
                    return new UHttpException(new UHttpError(
                        UHttpErrorType.CertificateError, authentication.Message, authentication));
                case HttpFieldValidationException invalidField:
                    // A header or trailer field the caller set cannot be sent (RFC 9110 Sections 5.1
                    // and 5.5): the same non-retryable InvalidRequest HTTP/2 reports (#243).
                    return new UHttpException(new UHttpError(
                        UHttpErrorType.InvalidRequest, invalidField.Message, invalidField));
                default:
                    // The shared HTTP/1.1 mapping (#669): request faults are InvalidRequest; response
                    // faults are NetworkError or LimitExceeded (by kind), I/O failures NetworkError.
                    return Http11Failure.TryMap(ex) ??
                        new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex.Message, ex));
            }
        }

        /// <summary>
        /// The error type of a classified TLS handshake failure (#906, #1351): a certificate verdict is
        /// <see cref="UHttpErrorType.CertificateError"/>, a negotiation or platform failure
        /// <see cref="UHttpErrorType.TlsError"/> (RFC 8446 section 6.2: negotiation alerts are not
        /// certificate alerts), a backend the build lacks <see cref="UHttpErrorType.InvalidRequest"/>
        /// (client configuration). None is retryable: the same handshake gets the same answer.
        /// </summary>
        internal static UHttpErrorType MapTlsFailure(TlsFailureCategory category)
        {
            switch (category)
            {
                case TlsFailureCategory.Certificate:
                    return UHttpErrorType.CertificateError;
                case TlsFailureCategory.Configuration:
                    return UHttpErrorType.InvalidRequest;
                case TlsFailureCategory.Negotiation:
                case TlsFailureCategory.PlatformCapability:
                default:
                    return UHttpErrorType.TlsError;
            }
        }
    }
}
