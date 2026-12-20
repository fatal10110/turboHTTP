using System;
using System.Net;
using TurboHTTP.Core;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// An OAuth 2.0 token request failed: the token endpoint answered with an error (RFC 6749 section
    /// 5.2), its token response was unusable (missing <c>access_token</c>, an unsupported
    /// <c>token_type</c>, or an ID token that failed validation, OpenID Connect Core 1.0 sections
    /// 3.1.3.7 and 12.2), no refresh token is available, or TurboHTTP.JSON, which parses the token
    /// response, is not registered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is a <see cref="UHttpException"/>, so it reaches the caller unchanged when it is raised
    /// inside a request pipeline (for example by <see cref="OAuthTokenProvider"/> under
    /// <see cref="AuthInterceptor"/>). <see cref="UHttpException.HttpError"/> has the type
    /// <see cref="UHttpErrorType.HttpError"/> and the token endpoint's status for an error response
    /// (retryable only for a 5xx status), <see cref="UHttpErrorType.InvalidRequest"/> when no refresh
    /// token is available or TurboHTTP.JSON is not registered (checked before any token request is
    /// sent; the message names the module), and <see cref="UHttpErrorType.Unknown"/> for an unusable token response.
    /// </para>
    /// <para>
    /// The message never contains a token, a request body or <see cref="ErrorDescription"/>.
    /// </para>
    /// </remarks>
    public sealed class OAuthException : UHttpException
    {
        internal OAuthException(
            UHttpErrorType type,
            string message,
            HttpStatusCode? statusCode = null,
            string error = null,
            string errorDescription = null,
            string errorUri = null,
            bool reauthorizationRequired = false,
            Exception innerException = null)
            : base(new UHttpError(type, message, innerException, statusCode))
        {
            Error = error;
            ErrorDescription = errorDescription;
            ErrorUri = errorUri;
            ReauthorizationRequired = reauthorizationRequired;
        }

        /// <summary>
        /// The <c>error</c> code of the token endpoint's error response (RFC 6749 section 5.2), for
        /// example <c>invalid_grant</c> or <c>invalid_client</c>; <c>null</c> when the failure is not an
        /// error response, or the response carried no JSON <c>error</c> string within the RFC's
        /// character set.
        /// </summary>
        public string Error { get; }

        /// <summary>
        /// The <c>error_description</c> of the error response (RFC 6749 section 5.2), meant for the
        /// developer; <c>null</c> when absent, not a string, longer than 1024 characters or outside the
        /// RFC's character set.
        /// </summary>
        public string ErrorDescription { get; }

        /// <summary>
        /// The <c>error_uri</c> of the error response (RFC 6749 section 5.2); <c>null</c> under the same
        /// conditions as <see cref="ErrorDescription"/>.
        /// </summary>
        public string ErrorUri { get; }

        /// <summary>
        /// <c>true</c> when the grant can no longer be used and the user must authorize again: the
        /// token endpoint answered <c>invalid_grant</c> (a refresh then removes the stored token), or no
        /// refresh token is available. Other failures leave the stored token as it was.
        /// </summary>
        public bool ReauthorizationRequired { get; }

        /// <inheritdoc/>
        public override string ToString()
        {
            return Error == null
                ? $"OAuthException: {HttpError}"
                : $"OAuthException: {HttpError} (error={Error})";
        }
    }
}
