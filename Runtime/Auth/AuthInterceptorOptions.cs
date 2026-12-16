using System;
using System.Collections.Generic;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// Settings for <see cref="AuthInterceptor"/>: the authorization scheme, the origins the token
    /// may be sent to, whether an <c>Authorization</c> header already on the request is replaced, and
    /// whether the token may be sent over cleartext <c>http</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="AuthInterceptor"/> copies these values when it is constructed; changing the options
    /// afterwards does not affect an existing interceptor.
    /// </remarks>
    public sealed class AuthInterceptorOptions
    {
        /// <summary>
        /// Authorization scheme written before the token (for example <c>"Bearer"</c> or
        /// <c>"Basic"</c>). <c>null</c> or empty writes the token alone. Default: <c>"Bearer"</c>.
        /// </summary>
        public string Scheme { get; set; } = "Bearer";

        /// <summary>
        /// Origins (scheme, host and port, such as <c>https://api.example.com</c>) the token may be
        /// sent to. A request to any other origin passes through without an <c>Authorization</c>
        /// header from the interceptor, and the token provider is not asked for a token.
        /// When the list is empty (the default) the token is attached for every origin the client
        /// is used with, so use a dedicated client per authenticated origin or fill this list.
        /// </summary>
        /// <remarks>
        /// Each entry must be an absolute <c>http</c> or <c>https</c> URI without user info, path,
        /// query or fragment (a trailing <c>/</c> is allowed). The port is compared as well, so
        /// <c>https://api.example.com</c> (port 443) does not match <c>https://api.example.com:8443</c>
        /// or <c>http://api.example.com</c>.
        /// </remarks>
        public IList<Uri> AllowedOrigins { get; } = new List<Uri>();

        /// <summary>
        /// When <c>false</c> (the default), a request that already carries an <c>Authorization</c>
        /// header, for example one set with <c>WithBearerToken</c>, is sent unchanged and the token
        /// provider is not asked for a token. When <c>true</c>, the interceptor replaces that header
        /// with its own credential for the origins it authenticates.
        /// </summary>
        public bool OverrideExistingAuthorization { get; set; }

        /// <summary>
        /// When <c>true</c>, a <c>401 Unauthorized</c> response to a request that carried the
        /// interceptor's token makes the interceptor ask the provider for a replacement
        /// (<see cref="IAuthTokenInvalidator.InvalidateTokenAsync"/>) and send the request once more
        /// with it (RFC 6750 section 3.1, RFC 9110 section 15.5.2). The response to that retry is
        /// returned as is, including a second <c>401</c>. Default: <c>false</c>.
        /// </summary>
        /// <remarks>
        /// The token provider must implement <see cref="IAuthTokenInvalidator"/> (as
        /// <see cref="OAuthTokenProvider"/> does), or the interceptor constructor throws. No retry is
        /// made when the request body cannot be sent twice, when the interceptor attached no token,
        /// or when the <c>401</c> comes from a redirect hop to another origin. The first
        /// <c>401</c> body is discarded. A failure of the replacement (for example a rejected refresh
        /// token) is thrown to the caller.
        /// </remarks>
        public bool RetryOnUnauthorized { get; set; }

        /// <summary>
        /// When <c>false</c> (the default), the token is attached only to <c>https</c> requests and to
        /// loopback hosts (<c>localhost</c>, <c>127.0.0.0/8</c>, <c>::1</c>); a request to any other
        /// <c>http</c> URL passes through without an <c>Authorization</c> header from the
        /// interceptor, and the token provider is not asked for a token (RFC 6750 section 5.3,
        /// RFC 7617 section 4). When <c>true</c>, the token is also sent over cleartext connections.
        /// </summary>
        /// <remarks>
        /// The check applies to every hop, so an <c>https</c> request redirected to an <c>http</c> URL
        /// does not carry the token on that hop. An <c>http</c> entry in <see cref="AllowedOrigins"/>
        /// still receives no token unless it is a loopback host or this option is <c>true</c>.
        /// This setting is independent of the platform cleartext policy, which decides only whether
        /// an <c>http</c> request may be sent at all. Enable it only for trusted networks, for example
        /// a development server on a LAN.
        /// </remarks>
        public bool AllowCleartext { get; set; }
    }
}
