using System;
using System.Net;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// Configuration settings for OAuth 2.0 flows.
    /// </summary>
    public sealed class OAuthConfig
    {
        /// <summary> Gets or sets the OAuth client identifier. </summary>
        public string ClientId { get; set; }
        /// <summary> Gets or sets the authorization endpoint URI. </summary>
        public Uri AuthorizationEndpoint { get; set; }
        /// <summary> Gets or sets the token endpoint URI. </summary>
        public Uri TokenEndpoint { get; set; }
        /// <summary> Gets or sets the redirect URI used in authorization flows. </summary>
        public Uri RedirectUri { get; set; }
        /// <summary> Gets or sets the scopes to request. </summary>
        public string[] Scopes { get; set; } = Array.Empty<string>();
        /// <summary> Gets or sets whether to use PKCE (Proof Key for Code Exchange). Default is true. </summary>
        public bool UsePkce { get; set; } = true;
        /// <summary> Gets or sets whether to attempt discovering endpoints via OIDC discovery. </summary>
        public bool UseOidcDiscovery { get; set; }
        /// <summary> Gets or sets whether to allow non-HTTPS endpoints for development purposes. </summary>
        public bool AllowInsecureEndpointsForDevelopment { get; set; }
        /// <summary> Gets or sets whether empty scopes are permitted. </summary>
        public bool AllowEmptyScopes { get; set; }
        /// <summary>
        /// Gets or sets the OpenID Provider's issuer identifier, compared exactly (ordinal, no URI
        /// normalization) with the <c>iss</c> claim of the ID token returned by
        /// <see cref="OAuthClient.ExchangeCodeAsync"/> (OpenID Connect Core 1.0 section 3.1.3.7).
        /// <see cref="OAuthClient.ResolveEndpointsAsync"/> sets it on the config it returns from the
        /// validated discovery document; when it is already set, the discovered issuer must equal it.
        /// <c>null</c> (the default) skips the issuer comparison, though the <c>iss</c> claim must
        /// still be present.
        /// </summary>
        public string Issuer { get; set; }

        /// <summary> Validates that the configuration is complete and correct. </summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(ClientId))
                throw new ArgumentException("OAuth ClientId is required.", nameof(ClientId));

            if (AuthorizationEndpoint == null)
                throw new ArgumentNullException(nameof(AuthorizationEndpoint));
            if (TokenEndpoint == null)
                throw new ArgumentNullException(nameof(TokenEndpoint));
            if (RedirectUri == null)
                throw new ArgumentNullException(nameof(RedirectUri));

            ValidateHttpsEndpoint(AuthorizationEndpoint, nameof(AuthorizationEndpoint), AllowInsecureEndpointsForDevelopment);
            ValidateHttpsEndpoint(TokenEndpoint, nameof(TokenEndpoint), AllowInsecureEndpointsForDevelopment);

            if (!RedirectUri.IsAbsoluteUri)
                throw new ArgumentException("RedirectUri must be absolute.", nameof(RedirectUri));

            if (!AllowEmptyScopes && (Scopes == null || Scopes.Length == 0))
                throw new ArgumentException("At least one scope is required.", nameof(Scopes));
        }

        private static void ValidateHttpsEndpoint(Uri uri, string paramName, bool allowInsecure)
        {
            if (uri == null)
                throw new ArgumentNullException(paramName);

            if (allowInsecure)
                return;

            if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) && !IsLocalhostUri(uri))
            {
                throw new ArgumentException($"{paramName} must use HTTPS (except localhost development endpoints).", paramName);
            }
        }

        internal static bool IsLocalhostUri(Uri uri)
        {
            if (uri == null)
                return false;

            if (uri.IsLoopback)
                return true;

            var host = uri.Host;
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                return true;

            if (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
                return true;

            return false;
        }
    }

    /// <summary> Represents a request to an OAuth authorization endpoint. </summary>
    public sealed class OAuthAuthorizationRequest
    {
        /// <summary>The URL to open in the user's browser. Read-only.</summary>
        public Uri AuthorizationUri { get; internal set; }
        /// <summary>The <c>state</c> value in <see cref="AuthorizationUri"/>; compare it with the returned one using <see cref="OAuthClient.ValidateState"/>. Read-only.</summary>
        public string State { get; internal set; }
        /// <summary>The OpenID Connect <c>nonce</c>, when requested (the scope contains <c>openid</c>); pass it as <see cref="OAuthCodeExchangeRequest.Nonce"/> so the ID token's <c>nonce</c> claim is checked. Read-only.</summary>
        public string Nonce { get; internal set; }
        /// <summary>The PKCE code verifier (RFC 7636); keep it secret and pass it to the code exchange. Read-only.</summary>
        public string CodeVerifier { get; internal set; }
        /// <summary>The PKCE S256 code challenge sent in <see cref="AuthorizationUri"/>. Read-only.</summary>
        public string CodeChallenge { get; internal set; }
    }

    /// <summary> Represents a request to exchange an authorization code for tokens. </summary>
    public sealed class OAuthCodeExchangeRequest
    {
        /// <summary>The client configuration used for the request.</summary>
        public OAuthConfig Config { get; set; }
        /// <summary>The authorization code returned to the redirect URI.</summary>
        public string AuthorizationCode { get; set; }
        /// <summary>The PKCE code verifier (RFC 7636) that matches the challenge sent in the authorization request; <c>null</c> when PKCE is not used.</summary>
        public string CodeVerifier { get; set; }
        /// <summary>The redirect URI used in the authorization request; must match it exactly.</summary>
        public string RedirectUri { get; set; }
        /// <summary>
        /// The <c>nonce</c> sent in the authorization request (<see cref="OAuthAuthorizationRequest.Nonce"/>).
        /// When set, the ID token must carry a <c>nonce</c> claim with exactly this value (OpenID Connect
        /// Core 1.0 section 3.1.3.7); <c>null</c> skips the nonce check.
        /// </summary>
        public string Nonce { get; set; }
        /// <summary>
        /// Key under which <see cref="OAuthClient.ExchangeCodeAsync"/> stores the exchanged token in
        /// <see cref="OAuthClient.TokenStore"/>, so <see cref="OAuthClient.GetValidTokenAsync"/> and
        /// <see cref="OAuthTokenProvider"/> find it; for example
        /// <see cref="OAuthClient.BuildTokenStoreKey"/>. Blank (the default) stores nothing.
        /// </summary>
        public string TokenStoreKey { get; set; }
    }

    /// <summary> Represents a request to refresh an existing OAuth token. </summary>
    public sealed class OAuthRefreshRequest
    {
        /// <summary>The client configuration used for the request.</summary>
        public OAuthConfig Config { get; set; }
        /// <summary>The refresh token to present to the token endpoint.</summary>
        public string RefreshToken { get; set; }
        /// <summary>Space-delimited scope sent with the refresh request when not blank; it is also part of the default token-store key.</summary>
        public string Scope { get; set; }
        /// <summary>Key of the stored token to update; when blank it is derived with <see cref="OAuthClient.BuildTokenStoreKey"/> from the config and <see cref="Scope"/>.</summary>
        public string TokenStoreKey { get; set; }
    }

    /// <summary> Stores OpenID Provider discovery metadata. </summary>
    public sealed class OpenIdProviderMetadata
    {
        /// <summary>The <c>authorization_endpoint</c> of the provider; <c>null</c> when it did not publish one. Read-only.</summary>
        public Uri AuthorizationEndpoint { get; internal set; }
        /// <summary>The <c>token_endpoint</c> of the provider; <c>null</c> when it did not publish one. Read-only.</summary>
        public Uri TokenEndpoint { get; internal set; }
        /// <summary>The <c>issuer</c> identifier of the provider. <see cref="OAuthClient.DiscoverAsync"/> only returns metadata whose issuer is present, absolute, <c>https</c> (or loopback <c>http</c> for a loopback discovery endpoint) and identical to the issuer the discovery URL was built from, so it is never <c>null</c> there. Read-only.</summary>
        public Uri Issuer { get; internal set; }
        /// <summary>The <c>issuer</c> string exactly as the document published it (no URI normalization).</summary>
        internal string IssuerIdentifier { get; set; }
    }
}
