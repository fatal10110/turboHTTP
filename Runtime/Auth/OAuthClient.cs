using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// A client for performing OAuth 2.0 authorization, token exchange, and refresh operations.
    /// </summary>
    public sealed class OAuthClient : IDisposable
    {
        private readonly UHttpClient _client;
        private readonly bool _ownsClient;
        private readonly ITokenStore _tokenStore;
        // The default store, created and disposed by this client; null when the caller passed one.
        private readonly InMemoryTokenStore _ownedStore;
        private readonly Func<DateTime> _utcNow;
        private readonly TimeSpan _defaultRefreshSkew;

        // Leeway for the ID token's exp claim against the device clock (OpenID Connect Core 1.0
        // section 2: "some small leeway, usually no more than a few minutes").
        private const double IdTokenExpiryLeewaySeconds = 120;
        private const string OidcWellKnownSuffix = "/.well-known/openid-configuration";
        private const string WellKnownPrefix = "/.well-known/";
        private static readonly char[] QueryOrFragmentStart = { '?', '#' };

        // One in-flight refresh per token-store key (#744). _refreshLock owns _refreshFlights: the
        // caller that finds no entry adds one and starts RunRefreshFlightAsync, which removes the entry
        // before it completes the shared task, so a key holds state only while its refresh runs (#743).
        // Every waiter awaits the same task with its own token, so one caller's cancellation never
        // cancels the refresh for the others; the refresh itself runs on _lifetimeCts (Dispose).
        private readonly object _refreshLock = new object();
        private readonly Dictionary<string, Task<OAuthToken>> _refreshFlights
            = new Dictionary<string, Task<OAuthToken>>(StringComparer.Ordinal);
        private readonly CancellationTokenSource _lifetimeCts = new CancellationTokenSource();
        private int _disposed;

        // Validated discovery documents of UseOidcDiscovery configs, by issuer (#742). _discoveryLock
        // owns the map; an entry is added only after its document passed the issuer checks, and the
        // map is cleared when it would exceed MaxCachedDiscoveries issuers.
        private const int MaxCachedDiscoveries = 8;
        private readonly object _discoveryLock = new object();
        private readonly Dictionary<string, OpenIdProviderMetadata> _discoveries
            = new Dictionary<string, OpenIdProviderMetadata>(StringComparer.Ordinal);

        // RFC 6749 section 5.2 error codes, the only ones a message names.
        private static readonly string[] RegisteredErrorCodes =
        {
            "invalid_request", "invalid_client", "invalid_grant", "unauthorized_client",
            "unsupported_grant_type", "invalid_scope"
        };

        private const int MaxErrorParameterLength = 1024;

        /// <summary> Initializes a new instance of <see cref="OAuthClient"/>. </summary>
        public OAuthClient(
            UHttpClient client = null,
            ITokenStore tokenStore = null,
            Func<DateTime> utcNow = null,
            TimeSpan? defaultRefreshSkew = null)
        {
            _client = client ?? new UHttpClient();
            _ownsClient = client == null;
            if (tokenStore == null)
            {
                _ownedStore = new InMemoryTokenStore();
                _tokenStore = _ownedStore;
            }
            else
            {
                _tokenStore = tokenStore;
            }

            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _defaultRefreshSkew = defaultRefreshSkew ?? TimeSpan.FromMinutes(1);
        }

        /// <summary>The token store this client reads and writes: the one passed to the constructor, or the default <see cref="InMemoryTokenStore"/> this client created (disposed with the client). Use it to store, read or remove tokens yourself, for example on sign-out. Thread-safe.</summary>
        public ITokenStore TokenStore => _tokenStore;

        /// <summary>Creates an authorization request. A <see cref="OAuthConfig.UseOidcDiscovery"/> config without an <see cref="OAuthConfig.AuthorizationEndpoint"/> gets it from the issuer's discovery document first.</summary>
        /// <exception cref="ArgumentException">The config is invalid (see <see cref="OAuthConfig.Validate"/>).</exception>
        /// <exception cref="InvalidOperationException">Discovery was needed and the document failed validation (see <see cref="DiscoverAsync"/>) or names another issuer.</exception>
        /// <exception cref="UHttpException">Discovery was needed and the discovery request failed.</exception>
        public Task<OAuthAuthorizationRequest> CreateAuthorizationRequestAsync(
            OAuthConfig config,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            if (config == null) throw new ArgumentNullException(nameof(config));
            config.Validate();
            if (config.NeedsDiscovery)
                return CreateDiscoveredAuthorizationRequestAsync(config, ct);
            ct.ThrowIfCancellationRequested();

            return Task.FromResult(BuildAuthorizationRequest(config));
        }

        private async Task<OAuthAuthorizationRequest> CreateDiscoveredAuthorizationRequestAsync(
            OAuthConfig config,
            CancellationToken ct)
        {
            var resolved = await ResolveConfigAsync(config, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return BuildAuthorizationRequest(resolved);
        }

        private static OAuthAuthorizationRequest BuildAuthorizationRequest(OAuthConfig config)
        {
            var state = GenerateOpaqueToken(32);
            var nonce = ContainsScope(config.Scopes, "openid") ? GenerateOpaqueToken(24) : null;

            string verifier = null;
            string challenge = null;
            if (config.UsePkce)
            {
                verifier = PkceUtility.GenerateCodeVerifier();
                challenge = PkceUtility.CreateS256CodeChallenge(verifier);
            }

            var query = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["response_type"] = "code",
                ["client_id"] = config.ClientId,
                // RFC 6749 3.1.2.3 / 4.1.3: the registered string, not Uri.ToString() (which adds a
                // trailing "/" to authority-only URIs and unescapes) (#741).
                ["redirect_uri"] = config.RedirectUri.OriginalString,
                ["scope"] = string.Join(" ", config.Scopes ?? Array.Empty<string>()),
                ["state"] = state
            };

            if (nonce != null)
                query["nonce"] = nonce;

            if (config.UsePkce)
            {
                query["code_challenge"] = challenge;
                query["code_challenge_method"] = "S256";
            }

            var uri = AppendQuery(config.AuthorizationEndpoint, query);
            return new OAuthAuthorizationRequest
            {
                AuthorizationUri = uri,
                State = state,
                Nonce = nonce,
                CodeVerifier = verifier,
                CodeChallenge = challenge
            };
        }

        /// <summary>Applies OIDC discovery to <paramref name="config"/>. Without <c>UseOidcDiscovery</c> it returns <paramref name="config"/> itself; otherwise it returns a validated copy whose endpoints come from <see cref="DiscoverAsync"/> where the provider named them. The input is not changed. Thread-safe.</summary>
        /// <remarks>The returned copy's <see cref="OAuthConfig.Issuer"/> is the discovered issuer, which <see cref="ExchangeCodeAsync"/> then requires in the ID token's <c>iss</c> claim.</remarks>
        /// <exception cref="InvalidOperationException">The discovery document fails validation (see <see cref="DiscoverAsync"/>), or <see cref="OAuthConfig.Issuer"/> is set and differs from the discovered issuer.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        public async Task<OAuthConfig> ResolveEndpointsAsync(
            OAuthConfig config,
            Uri discoveryEndpoint,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (!config.UseOidcDiscovery)
                return config;

            // DiscoverAsync has already required the issuer and compared it with the discovery URL.
            var metadata = await DiscoverAsync(discoveryEndpoint, ct).ConfigureAwait(false);
            return ApplyDiscovery(config, metadata, replaceConfiguredEndpoints: true);
        }

        /// <summary>Exchanges an authorization code for an OAuth token. The token request does not follow redirects. When the response carries an ID token, its <c>iss</c> (against <see cref="OAuthConfig.Issuer"/> when set), <c>aud</c>/<c>azp</c> (the client id), <c>exp</c> and <c>nonce</c> (against <see cref="OAuthCodeExchangeRequest.Nonce"/> when set) claims are validated (OpenID Connect Core 1.0 section 3.1.3.7); the signature is not. A <see cref="OAuthConfig.UseOidcDiscovery"/> config without a <see cref="OAuthConfig.TokenEndpoint"/> gets it from the issuer's discovery document first.</summary>
        /// <exception cref="OAuthException">TurboHTTP.JSON is not registered (<see cref="UHttpErrorType.InvalidRequest"/>, checked before any request is sent; the message names the module), the token endpoint answered with an error status (<see cref="OAuthException.Error"/> holds the RFC 6749 section 5.2 code when the body carried one), the token response is invalid, an ID token required by the <c>openid</c> scope is missing, or the ID token fails claim validation.</exception>
        /// <exception cref="UHttpException">The request failed, or the token endpoint answered with a redirect.</exception>
        /// <remarks>When <see cref="OAuthCodeExchangeRequest.TokenStoreKey"/> is set, the validated token is stored under it in <see cref="TokenStore"/> (a token that fails validation is not stored); once the token response is received that write is not cancelled by <paramref name="ct"/>. When it is blank, nothing is stored.</remarks>
        /// <exception cref="InvalidOperationException">Discovery was needed and the document failed validation or names another issuer.</exception>
        public async Task<OAuthToken> ExchangeCodeAsync(
            OAuthCodeExchangeRequest request,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (request.Config == null) throw new ArgumentException("Config is required.", nameof(request));
            if (string.IsNullOrWhiteSpace(request.AuthorizationCode))
                throw new ArgumentException("Authorization code is required.", nameof(request));

            request.Config.Validate();
            // Before discovery and the POST (#753): the authorization code is single-use.
            ThrowIfJsonModuleMissing();
            // Read before the first await, like every other request field (#751).
            var storeKey = string.IsNullOrWhiteSpace(request.TokenStoreKey) ? null : request.TokenStoreKey;
            var code = request.AuthorizationCode;
            var redirectUri = request.RedirectUri;
            var codeVerifier = request.CodeVerifier;
            var nonce = request.Nonce;

            var config = await ResolveConfigAsync(request.Config, ct).ConfigureAwait(false);
            var form = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = config.ClientId,
                ["redirect_uri"] = redirectUri ?? config.RedirectUri.OriginalString
            };

            if (!string.IsNullOrEmpty(codeVerifier))
                form["code_verifier"] = codeVerifier;

            using var response = await SendTokenRequestAsync(config.TokenEndpoint, form, ct)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw CreateErrorResponseException(response, "authorization code");

            var token = ParseTokenResponse(response.GetBodyAsString());
            ValidateOidcTokenPresence(config, token);
            if (!string.IsNullOrEmpty(token.IdToken))
                ValidateIdTokenClaims(config, nonce, token.IdToken);
            if (storeKey != null)
                await PersistTokenAsync(storeKey, token).ConfigureAwait(false);
            return token;
        }

        /// <summary>
        /// Refreshes the token stored under the request's key (or the key built from its config and
        /// scope) through the token endpoint, whether or not the stored token has expired locally.
        /// </summary>
        /// <remarks>
        /// Concurrent refreshes for one key share a single token request: every caller receives its
        /// token or its failure, and a failed refresh is not repeated by the waiters (#744). The
        /// refresh token sent is the stored one when the store holds a token, so a token rotated by
        /// an earlier refresh is never presented again; <see cref="OAuthRefreshRequest.RefreshToken"/>
        /// is used only while the store is empty (#746). Cancelling <paramref name="ct"/> stops this
        /// caller's wait; the shared refresh continues for the other callers. A refreshed ID token is
        /// validated like the first one and must keep its <c>iss</c>, <c>sub</c> and <c>aud</c>
        /// (OpenID Connect Core 1.0 section 12.2); a rejected one leaves the stored token unchanged. A refresh
        /// response without an ID token keeps the stored one.
        /// </remarks>
        /// <exception cref="OAuthException">TurboHTTP.JSON is not registered
        /// (<see cref="UHttpErrorType.InvalidRequest"/>, checked before any request is sent; the message
        /// names the module), no refresh token is available, the token endpoint answered
        /// with an error (only <c>invalid_grant</c> removes the stored token and sets
        /// <see cref="OAuthException.ReauthorizationRequired"/>), or the token response or its ID token
        /// failed validation.</exception>
        /// <exception cref="UHttpException">The token request or, when discovery was needed, the discovery request failed.</exception>
        /// <exception cref="InvalidOperationException">Discovery was needed and the document failed validation (see <see cref="DiscoverAsync"/>) or names another issuer.</exception>
        public async Task<OAuthToken> RefreshTokenAsync(
            OAuthRefreshRequest request,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (request.Config == null) throw new ArgumentException("Config is required.", nameof(request));
            if (string.IsNullOrWhiteSpace(request.RefreshToken))
                throw new ArgumentException("Refresh token is required.", nameof(request));

            request.Config.Validate();
            ThrowIfJsonModuleMissing();

            var key = string.IsNullOrWhiteSpace(request.TokenStoreKey)
                ? BuildTokenStoreKey(request.Config, request.Scope)
                : request.TokenStoreKey;
            var scope = request.Scope;
            var refreshToken = request.RefreshToken;

            var config = await ResolveConfigAsync(request.Config, ct).ConfigureAwait(false);
            return await RefreshSharedAsync(
                    key, config, scope, refreshToken, presentedAccessToken: null, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Refreshes the token stored under <paramref name="key"/> through the token endpoint after a
        /// resource server rejected <paramref name="rejectedAccessToken"/> (RFC 6750 section 3.1),
        /// regardless of the token's local expiry time.
        /// </summary>
        /// <param name="key">Token-store key of the token to replace.</param>
        /// <param name="refreshRequest">Config and scope for the refresh; its
        /// <see cref="OAuthRefreshRequest.RefreshToken"/> is used only when the store holds no token,
        /// and its <see cref="OAuthRefreshRequest.TokenStoreKey"/> is ignored. The object is not
        /// modified.</param>
        /// <param name="rejectedAccessToken">The access token the server rejected. When the stored
        /// token's access token already differs from it, another caller has replaced it and the
        /// stored token is returned without a token request. When the store holds no token, the
        /// method returns <c>null</c>. Pass <c>null</c> to refresh unconditionally.</param>
        /// <param name="ct">Cancels this caller's wait; a refresh shared with other callers continues.</param>
        /// <returns>The replacement token, or <c>null</c> when the store holds no token for
        /// <paramref name="key"/> and <paramref name="rejectedAccessToken"/> is set.</returns>
        /// <exception cref="OAuthException">TurboHTTP.JSON is not registered
        /// (<see cref="UHttpErrorType.InvalidRequest"/>, checked before any request is sent; the message
        /// names the module), no refresh token is available, or the token endpoint
        /// rejected the refresh (<see cref="OAuthException.Error"/>; for <c>invalid_grant</c> the stored
        /// token is removed and <see cref="OAuthException.ReauthorizationRequired"/> is set), or the
        /// token response or its ID token failed validation.</exception>
        /// <exception cref="UHttpException">The token request or, when discovery was needed, the discovery request failed.</exception>
        /// <exception cref="InvalidOperationException">Discovery was needed and the document failed validation (see <see cref="DiscoverAsync"/>) or names another issuer.</exception>
        public async Task<OAuthToken> ForceRefreshTokenAsync(
            string key,
            OAuthRefreshRequest refreshRequest,
            string rejectedAccessToken,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("Token store key is required.", nameof(key));
            if (refreshRequest == null) throw new ArgumentNullException(nameof(refreshRequest));
            if (refreshRequest.Config == null)
                throw new ArgumentException("Config is required.", nameof(refreshRequest));

            refreshRequest.Config.Validate();
            ThrowIfJsonModuleMissing();
            var scope = refreshRequest.Scope;
            var refreshToken = refreshRequest.RefreshToken;

            var config = await ResolveConfigAsync(refreshRequest.Config, ct).ConfigureAwait(false);
            return await RefreshSharedAsync(
                    key,
                    config,
                    scope,
                    refreshToken,
                    string.IsNullOrEmpty(rejectedAccessToken) ? null : rejectedAccessToken,
                    ct)
                .ConfigureAwait(false);
        }

        /// <summary>Fetches the provider metadata document (OpenID Connect Discovery; RFC 8414) from <paramref name="discoveryEndpoint"/>, which must be <c>https://</c> or a localhost URI and a well-known URL: <c>{issuer}/.well-known/openid-configuration</c> (OpenID Connect Discovery 1.0 section 4.1) or <c>https://host/.well-known/{suffix}{issuer path}</c> (RFC 8414 section 3.1); a query is allowed and ignored for the issuer. The request carries no authorization and does not follow redirects. The document's <c>issuer</c> must be present, absolute, <c>https</c> (loopback <c>http</c> only for a loopback endpoint) and identical, as a string, to the issuer the URL was built from (that issuer with or without its terminating <c>/</c>, which the URL construction removes) (OpenID Connect Discovery 1.0 section 4.3, RFC 8414 section 3.3). Missing endpoint fields are <c>null</c>. Thread-safe.</summary>
        /// <exception cref="ArgumentException">The endpoint is not https and not localhost, contains user information, or is not a well-known discovery URL.</exception>
        /// <exception cref="UHttpException">The request failed, or the server answered with a non-2xx status, a redirect included.</exception>
        /// <exception cref="InvalidOperationException">TurboHTTP.JSON is not registered (checked before the request is sent; the message names the module), the document is not valid JSON, or its <c>issuer</c> is missing, is not an absolute https URL, or is not identical to the expected issuer.</exception>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        public async Task<OpenIdProviderMetadata> DiscoverAsync(Uri discoveryEndpoint, CancellationToken ct)
        {
            ThrowIfDisposed();
            if (discoveryEndpoint == null) throw new ArgumentNullException(nameof(discoveryEndpoint));
            if (!string.Equals(discoveryEndpoint.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                !OAuthConfig.IsLocalhostUri(discoveryEndpoint))
            {
                throw new ArgumentException("OIDC discovery endpoint must use HTTPS.", nameof(discoveryEndpoint));
            }

            // An issuer carries no credentials, and the URL would otherwise reach exception text.
            if (!string.IsNullOrEmpty(discoveryEndpoint.UserInfo))
            {
                throw new ArgumentException(
                    "OIDC discovery endpoint must not contain user information.", nameof(discoveryEndpoint));
            }

            var expectedIssuer = BuildExpectedIssuer(discoveryEndpoint);
            if (expectedIssuer == null)
            {
                throw new ArgumentException(
                    "OIDC discovery endpoint must be a well-known URL ('{issuer}/.well-known/openid-configuration' " +
                    "or 'https://host/.well-known/{suffix}{issuer path}') so the issuer can be validated.",
                    nameof(discoveryEndpoint));
            }

            // Before the GET (#753); the bridge's message names TurboHTTP.JSON.
            ProjectJsonBridge.GetRequiredDom("OIDC discovery");

            // No redirects (#752): RFC 8414 section 3.3 binds the issuer to the URL the metadata came from.
            using var response = await _client.Get(discoveryEndpoint.OriginalString)
                .WithMetadata(RequestMetadataKeys.SkipAuth, true)
                .WithMetadata(RequestMetadataKeys.FollowRedirects, false)
                .SendBufferedAsync(ct)
                .ConfigureAwait(false);
            ThrowIfRedirect(response, "OIDC discovery endpoint");
            response.EnsureSuccessStatusCode();

            var data = DeserializeToDictionary(response.GetBodyAsString());
            var issuer = ValidateDiscoveredIssuer(discoveryEndpoint, expectedIssuer, data);
            var metadata = new OpenIdProviderMetadata
            {
                AuthorizationEndpoint = CreateUriIfPresent(data, "authorization_endpoint"),
                TokenEndpoint = CreateUriIfPresent(data, "token_endpoint"),
                Issuer = issuer,
                IssuerIdentifier = issuer.OriginalString
            };

            return metadata;
        }

        /// <summary>Returns the stored token for <paramref name="key"/>, refreshing it first when it is expired (or within the refresh skew of expiring) and a refresh token and <paramref name="refreshRequest"/> are available. Concurrent callers for one key share a single refresh. Thread-safe.</summary>
        /// <returns>The token, or <c>null</c> when nothing is stored under the key, or when the stored token has expired and cannot be refreshed (<paramref name="refreshRequest"/> is <c>null</c> or the token has no refresh token). Without a refresh, a token within the refresh skew of expiring but not yet expired is returned as stored. A stored token that has expired is never returned without a refresh. The <paramref name="refreshRequest"/> object is not modified.</returns>
        /// <exception cref="ArgumentException"><paramref name="key"/> is blank, or <paramref name="refreshRequest"/> has no config.</exception>
        /// <exception cref="OAuthException">A refresh was needed and failed, or TurboHTTP.JSON is not registered (checked before the refresh request is sent): see <see cref="RefreshTokenAsync"/>.</exception>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        /// <exception cref="UHttpException">The token request or, when discovery was needed, the discovery request failed.</exception>
        /// <exception cref="InvalidOperationException">Discovery was needed and the document failed validation (see <see cref="DiscoverAsync"/>) or names another issuer.</exception>
        public Task<OAuthToken> GetValidTokenAsync(
            string key,
            OAuthRefreshRequest refreshRequest,
            CancellationToken ct)
        {
            return GetValidTokenCoreAsync(key, refreshRequest, ct).AsTask();
        }

        /// <summary>
        /// <see cref="GetValidTokenAsync"/> without a task for a stored token that needs no refresh (#756).
        /// <paramref name="refreshRequest"/> is read only once the stored token is found expired, and not again
        /// after that. Every failure is reported by the returned task.
        /// </summary>
        internal async ValueTask<OAuthToken> GetValidTokenCoreAsync(
            string key,
            OAuthRefreshRequest refreshRequest,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("Token store key is required.", nameof(key));

            var token = await _tokenStore.GetAsync(key, ct).ConfigureAwait(false);
            if (token == null)
                return null;

            if (!token.IsExpired(_utcNow(), _defaultRefreshSkew))
                return token;

            // Nothing can refresh it: hand it out only while it has not actually expired (#750).
            if (refreshRequest == null || string.IsNullOrWhiteSpace(token.RefreshToken))
                return token.IsExpired(_utcNow(), TimeSpan.Zero) ? null : token;

            var requestedConfig = refreshRequest.Config;
            if (requestedConfig == null)
                throw new ArgumentException("Config is required.", nameof(refreshRequest));
            ThrowIfJsonModuleMissing();
            var scope = refreshRequest.Scope;
            var config = await ResolveConfigAsync(requestedConfig, ct).ConfigureAwait(false);

            // Present the expired access token: when another caller has already replaced it, the
            // refresh returns the stored token without a token request (#745).
            return await RefreshSharedAsync(
                    key, config, scope, token.RefreshToken, token.AccessToken, ct)
                .ConfigureAwait(false);
        }

        /// <summary>Builds the default token-store key from the client id, the token endpoint and <paramref name="audienceOrScope"/>, so tokens for different clients, providers or audiences do not collide. The key is not a secret.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> is null.</exception>
        public static string BuildTokenStoreKey(OAuthConfig config, string audienceOrScope)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            var audience = audienceOrScope ?? string.Empty;
            return config.ClientId + "|" + config.TokenEndpoint + "|" + audience;
        }

        /// <summary>Whether <paramref name="token"/> is expired or within the client's refresh skew of expiring, by the client's clock. A <c>null</c> token counts as expired.</summary>
        public bool IsTokenExpired(OAuthToken token)
        {
            if (token == null)
                return true;

            return token.IsExpired(_utcNow(), _defaultRefreshSkew);
        }

        /// <summary>Checks the <c>state</c> returned by the authorization server against the value sent (RFC 6749 section 10.12). Call it before using an authorization code.</summary>
        /// <exception cref="ArgumentException"><paramref name="expectedState"/> is null or empty.</exception>
        /// <exception cref="InvalidOperationException">The values differ.</exception>
        public static void ValidateState(string expectedState, string actualState)
        {
            if (string.IsNullOrEmpty(expectedState))
                throw new ArgumentException("Expected state is required.", nameof(expectedState));

            if (!string.Equals(expectedState, actualState, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("OAuth state validation failed.");
            }
        }

        /// <summary>Cancels refreshes in flight (their waiters see the cancellation), disposes the <see cref="UHttpClient"/> when this client created it, and clears and disposes the default <see cref="InMemoryTokenStore"/> when this client created it (no store was passed to the constructor). A client or token store passed to the constructor stays owned by the caller. A refresh whose token response has already arrived still writes its token to a caller-owned store. Idempotent.</summary>
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            // Stops in-flight refreshes; their waiters observe the cancellation. The source is not
            // disposed: a refresh that is still unwinding may read its token.
            _lifetimeCts.Cancel();

            if (_ownsClient)
                _client.Dispose();

            // After _disposed is set: PersistTokenAsync clears a write that races this call.
            _ownedStore?.Dispose();
        }

        /// <summary>Number of keys with a refresh in flight (tests, #743).</summary>
        internal int InFlightRefreshCount
        {
            get
            {
                lock (_refreshLock)
                    return _refreshFlights.Count;
            }
        }

        private async Task<OAuthToken> RefreshSharedAsync(
            string key,
            OAuthConfig config,
            string scope,
            string fallbackRefreshToken,
            string presentedAccessToken,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // A joined refresh that returns the very token this caller presented (a refresh that
            // started from an older token and found the presented one in the store) is not an
            // answer for this caller: start one refresh of its own. Bounded to one extra round.
            for (var round = 0; ; round++)
            {
                TaskCompletionSource<OAuthToken> started = null;
                Task<OAuthToken> flight;
                lock (_refreshLock)
                {
                    ThrowIfDisposed();
                    if (!_refreshFlights.TryGetValue(key, out flight))
                    {
                        started = new TaskCompletionSource<OAuthToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                        flight = started.Task;
                        _refreshFlights.Add(key, flight);
                    }
                }

                if (started != null)
                {
                    // Owned by `started`: RunRefreshFlightAsync never throws, it completes `started`
                    // on every path and removes the map entry first.
                    _ = RunRefreshFlightAsync(key, config, scope, fallbackRefreshToken, presentedAccessToken, started);
                }

                var token = await AuthTaskWait.WaitAsync(flight, ct).ConfigureAwait(false);
                if (started != null || round > 0 || presentedAccessToken == null || token == null ||
                    !string.Equals(token.AccessToken, presentedAccessToken, StringComparison.Ordinal))
                {
                    return token;
                }
            }
        }

        private async Task RunRefreshFlightAsync(
            string key,
            OAuthConfig config,
            string scope,
            string fallbackRefreshToken,
            string presentedAccessToken,
            TaskCompletionSource<OAuthToken> flight)
        {
            OAuthToken token = null;
            Exception failure = null;
            try
            {
                token = await RefreshCoreAsync(
                        key, config, scope, fallbackRefreshToken, presentedAccessToken, _lifetimeCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // Remove before completing so a caller that sees the result and asks again starts anew.
            lock (_refreshLock)
            {
                if (_refreshFlights.TryGetValue(key, out var current) && ReferenceEquals(current, flight.Task))
                    _refreshFlights.Remove(key);
            }

            if (failure == null)
            {
                flight.TrySetResult(token);
            }
            else if (failure is OperationCanceledException)
            {
                flight.TrySetCanceled();
            }
            else
            {
                flight.TrySetException(failure);
                // Mark the failure observed: every waiter may have stopped waiting already.
                _ = flight.Task.Exception;
            }
        }

        private async Task<OAuthToken> RefreshCoreAsync(
            string key,
            OAuthConfig config,
            string scope,
            string fallbackRefreshToken,
            string presentedAccessToken,
            CancellationToken ct)
        {
            ThrowIfDisposed();
            var existing = await _tokenStore.GetAsync(key, ct).ConfigureAwait(false);

            // De-duplicate by token, not by clock (#745): the caller's token was already replaced.
            if (presentedAccessToken != null)
            {
                if (existing == null)
                    return null;
                if (!string.Equals(existing.AccessToken, presentedAccessToken, StringComparison.Ordinal))
                    return existing;
            }

            // The stored refresh token wins over the one the caller captured earlier, which an
            // earlier rotation may have retired (RFC 6749 section 6, #746).
            var refreshToken = existing != null && !string.IsNullOrWhiteSpace(existing.RefreshToken)
                ? existing.RefreshToken
                : fallbackRefreshToken;
            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                throw new OAuthException(
                    UHttpErrorType.InvalidRequest,
                    "No refresh token is available. Reauthorization is required.",
                    reauthorizationRequired: true);
            }

            var form = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = config.ClientId
            };

            if (!string.IsNullOrWhiteSpace(scope))
                form["scope"] = scope;

            using var response = await SendTokenRequestAsync(config.TokenEndpoint, form, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // RFC 6749 section 5.2, parsed (#747): only the invalid_grant code retires the grant.
                var failure = CreateErrorResponseException(response, "refresh");
                if (failure.ReauthorizationRequired)
                {
                    // Not cancellable once the response is received (#748): the rejected token must go.
                    await _tokenStore.RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
                }

                throw failure;
            }

            var token = ParseTokenResponse(response.GetBodyAsString());

            // OpenID Connect Core 1.0 section 12.2 (#1389): checked before anything is stored, so a
            // rejected ID token leaves the stored token as it was.
            if (!string.IsNullOrEmpty(token.IdToken))
                ValidateRefreshedIdToken(config, existing, token.IdToken);

            // RFC 6749 section 6: the server MAY issue a new refresh token; when it does not,
            // the client keeps using the one it just presented. OpenID Connect Core 1.0 section 12.2:
            // the response might not contain an id_token; the stored one is kept so a later refreshed
            // ID token is still compared with the one from the original authentication.
            var keepRefreshToken = string.IsNullOrEmpty(token.RefreshToken);
            var keepIdToken = string.IsNullOrEmpty(token.IdToken) && !string.IsNullOrEmpty(existing?.IdToken);
            if (keepRefreshToken || keepIdToken)
            {
                token = new OAuthToken(
                    token.AccessToken,
                    token.ExpiresAtUtc,
                    keepRefreshToken ? refreshToken : token.RefreshToken,
                    token.TokenType,
                    keepIdToken ? existing.IdToken : token.IdToken,
                    token.Scope);
            }

            await PersistTokenAsync(key, token).ConfigureAwait(false);
            return token;
        }

        // Once the token response is received the store write is not cancellable (#748): a rotated
        // refresh token the store never sees is lost, and the next refresh presents a retired one.
        // A write into the client's own store that races Dispose is undone, so a disposed client
        // keeps no token in memory (#749): Dispose sets _disposed (a full fence) before it clears
        // the store, and the read below is a full fence after the write, so either the read sees
        // the flag or the clear runs after the write.
        private async Task PersistTokenAsync(string key, OAuthToken token)
        {
            await _tokenStore.SetAsync(key, token, CancellationToken.None).ConfigureAwait(false);
            if (_ownedStore != null && Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                _ownedStore.Clear();
        }

        private async ValueTask<UHttpResponse> SendTokenRequestAsync(
            Uri endpoint,
            IDictionary<string, string> formFields,
            CancellationToken ct)
        {
            var formBody = BuildFormBody(formFields);
            var response = await _client
                .Post(endpoint.OriginalString)
                .WithHeader("Content-Type", "application/x-www-form-urlencoded")
                .WithBody(formBody)
                // Never attach (or fetch) the access token on token-endpoint requests: an OAuth
                // AuthInterceptor on _client would re-enter the refresh gate held by the caller.
                .WithMetadata(RequestMetadataKeys.SkipAuth, true)
                // A 307/308 would replay the code or refresh token to the Location (#752); the
                // grant is only ever sent to the configured token endpoint (RFC 6749 section 10.4).
                .WithMetadata(RequestMetadataKeys.FollowRedirects, false)
                .SendBufferedAsync(ct)
                .ConfigureAwait(false);
            try
            {
                ThrowIfRedirect(response, "token endpoint");
            }
            catch
            {
                response.Dispose();
                throw;
            }

            return response;
        }

        private OAuthToken ParseTokenResponse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw InvalidTokenResponse("Token endpoint returned an empty payload.");

            var data = ParseJsonObject(json, "Token response");
            var accessToken = GetString(data, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken))
                throw InvalidTokenResponse("Token response missing access_token.");

            var tokenType = GetString(data, "token_type");
            if (string.IsNullOrWhiteSpace(tokenType))
                tokenType = "Bearer";
            else if (!string.Equals(tokenType, "Bearer", StringComparison.OrdinalIgnoreCase))
                throw InvalidTokenResponse("Unsupported token_type. Only Bearer tokens are supported.");

            var expiresIn = GetNumber(data, "expires_in", fallback: 3600);

            return new OAuthToken(
                accessToken: accessToken,
                expiresAtUtc: _utcNow().AddSeconds(expiresIn),
                refreshToken: GetString(data, "refresh_token"),
                tokenType: "Bearer",
                idToken: GetString(data, "id_token"),
                scope: GetString(data, "scope"));
        }

        private static string BuildFormBody(IDictionary<string, string> fields)
        {
            var sb = new StringBuilder();
            var first = true;
            foreach (var pair in fields)
            {
                if (!first)
                    sb.Append('&');
                first = false;

                sb.Append(Uri.EscapeDataString(pair.Key ?? string.Empty));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(pair.Value ?? string.Empty));
            }

            return sb.ToString();
        }

        private static Uri AppendQuery(Uri baseUri, IDictionary<string, string> query)
        {
            // Start from the configured string: GetLeftPart/Query/ToString re-encode or unescape it
            // (#741). RFC 6749 section 3.1 keeps the endpoint's own query; a fragment is not allowed.
            var endpoint = baseUri.OriginalString.Trim();
            var fragment = endpoint.IndexOf('#');
            if (fragment >= 0)
                endpoint = endpoint.Substring(0, fragment);

            var sb = new StringBuilder(endpoint);
            var queryStart = endpoint.IndexOf('?');
            if (queryStart < 0)
                sb.Append('?');
            else if (queryStart < endpoint.Length - 1 && endpoint[endpoint.Length - 1] != '&')
                sb.Append('&');

            var first = true;
            foreach (var pair in query)
            {
                if (!first)
                    sb.Append('&');
                first = false;

                sb.Append(Uri.EscapeDataString(pair.Key));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(pair.Value ?? string.Empty));
            }

            return new Uri(sb.ToString());
        }

        private static bool ContainsScope(string[] scopes, string expected)
        {
            if (scopes == null || expected == null)
                return false;

            for (int i = 0; i < scopes.Length; i++)
            {
                if (string.Equals(scopes[i], expected, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static string GenerateOpaqueToken(int byteCount)
        {
            var bytes = new byte[byteCount];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private const string JsonRequiredBy = "OAuth token parsing";

        private static Dictionary<string, object> DeserializeToDictionary(string json)
        {
            // The document model is always LiteJson, so a custom JsonSerializer.Default cannot turn the
            // token response into a tree this code does not read (#1034).
            var result = ProjectJsonBridge.DeserializeDom(json, JsonRequiredBy);
            return result as Dictionary<string, object> ?? new Dictionary<string, object>(StringComparer.Ordinal);
        }

        // A missing TurboHTTP.JSON is a configuration error, not a bad response (#1550), and the token
        // methods check it before any request is sent (#753), so a single-use authorization code or a
        // refresh token is not spent on a response that cannot be parsed. The message is the bridge's
        // fixed text, naming the module and the feature: no token, code or secret.
        private static void ThrowIfJsonModuleMissing()
        {
            try
            {
                ProjectJsonBridge.GetRequiredDom(JsonRequiredBy);
            }
            catch (InvalidOperationException ex)
            {
                throw new OAuthException(UHttpErrorType.InvalidRequest, ex.Message, innerException: ex);
            }
        }

        private static Dictionary<string, object> ParseJsonObject(string json, string what)
        {
            // Outside the try: only a parse failure is "not valid JSON" (#1550).
            ThrowIfJsonModuleMissing();
            try
            {
                return DeserializeToDictionary(json);
            }
            catch (InvalidOperationException ex)
            {
                throw InvalidTokenResponse(what + " is not valid JSON.", ex);
            }
        }

        private static OAuthException InvalidTokenResponse(string message, Exception innerException = null)
        {
            return new OAuthException(UHttpErrorType.Unknown, message, innerException: innerException);
        }

        // RFC 6749 section 5.2: the error response is a JSON object; error, error_description and
        // error_uri are read from it, never searched for in the body (#747). Only a 4xx invalid_grant
        // marks the grant as unusable. The message names the status and a registered error code only.
        private static OAuthException CreateErrorResponseException(UHttpResponse response, string grant)
        {
            string error = null;
            string description = null;
            string errorUri = null;
            var body = response.GetBodyAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                Dictionary<string, object> data = null;
                try
                {
                    data = DeserializeToDictionary(body);
                }
                catch (InvalidOperationException)
                {
                    // Not JSON: the response carries no RFC 6749 section 5.2 parameters. Every token
                    // method checks for TurboHTTP.JSON before the POST, so only a registration
                    // cleared during the request lands here; the status error is still reported.
                }

                if (data != null)
                {
                    error = GetErrorParameter(data, "error", allowSpace: true);
                    description = GetErrorParameter(data, "error_description", allowSpace: true);
                    errorUri = GetErrorParameter(data, "error_uri", allowSpace: false);
                }
            }

            var status = (int)response.StatusCode;
            var reauthorize = status >= 400 && status < 500 &&
                              string.Equals(error, "invalid_grant", StringComparison.Ordinal);

            var message = new StringBuilder("The token endpoint rejected the ")
                .Append(grant)
                .Append(" request (HTTP ")
                .Append(status.ToString(CultureInfo.InvariantCulture));
            if (error != null && Array.IndexOf(RegisteredErrorCodes, error) >= 0)
                message.Append(", error ").Append(error);
            message.Append(").");
            if (reauthorize)
                message.Append(" Reauthorization is required.");

            return new OAuthException(
                UHttpErrorType.HttpError,
                message.ToString(),
                response.StatusCode,
                error,
                description,
                errorUri,
                reauthorize);
        }

        // A string parameter within the RFC 6749 section 5.2 character set (%x20-21 / %x23-5B /
        // %x5D-7E; error_uri without %x20) and MaxErrorParameterLength; anything else is null.
        private static string GetErrorParameter(IReadOnlyDictionary<string, object> data, string key, bool allowSpace)
        {
            if (!data.TryGetValue(key, out var value) || !(value is string text) ||
                text.Length == 0 || text.Length > MaxErrorParameterLength)
            {
                return null;
            }

            for (int i = 0; i < text.Length; i++)
            {
                var c = text[i];
                var allowed = c == 0x21 || (c >= 0x23 && c <= 0x5B) || (c >= 0x5D && c <= 0x7E) ||
                              (allowSpace && c == 0x20);
                if (!allowed)
                    return null;
            }

            return text;
        }

        // A UseOidcDiscovery config with an issuer gets its missing endpoints from the issuer's
        // discovery document (#742), fetched once per issuer by this client; any other config is
        // validated and returned as is.
        private async ValueTask<OAuthConfig> ResolveConfigAsync(OAuthConfig config, CancellationToken ct)
        {
            config.Validate();
            if (!config.NeedsDiscovery)
                return config;

            var issuer = config.Issuer;
            OpenIdProviderMetadata metadata;
            lock (_discoveryLock)
                _discoveries.TryGetValue(issuer, out metadata);

            var fetched = metadata == null;
            if (fetched)
                metadata = await DiscoverAsync(config.BuildDiscoveryUri(), ct).ConfigureAwait(false);

            var resolved = ApplyDiscovery(config, metadata, replaceConfiguredEndpoints: false);
            if (fetched)
            {
                lock (_discoveryLock)
                {
                    if (_discoveries.Count >= MaxCachedDiscoveries && !_discoveries.ContainsKey(issuer))
                        _discoveries.Clear();
                    _discoveries[issuer] = metadata;
                }
            }

            return resolved;
        }

        // A validated copy of config with the discovered issuer and endpoints. DiscoverAsync has
        // already checked the document's issuer against the discovery URL; a configured issuer must
        // also be identical to it.
        private static OAuthConfig ApplyDiscovery(
            OAuthConfig config,
            OpenIdProviderMetadata metadata,
            bool replaceConfiguredEndpoints)
        {
            if (!string.IsNullOrEmpty(config.Issuer) &&
                !string.Equals(config.Issuer, metadata.IssuerIdentifier, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "OIDC discovery issuer does not match the configured issuer.");
            }

            var resolved = CloneConfig(config);
            resolved.Issuer = metadata.IssuerIdentifier;
            if (metadata.AuthorizationEndpoint != null &&
                (replaceConfiguredEndpoints || resolved.AuthorizationEndpoint == null))
            {
                resolved.AuthorizationEndpoint = metadata.AuthorizationEndpoint;
            }

            if (metadata.TokenEndpoint != null && (replaceConfiguredEndpoints || resolved.TokenEndpoint == null))
                resolved.TokenEndpoint = metadata.TokenEndpoint;

            resolved.Validate(requireEndpoints: true);
            return resolved;
        }

        private static OAuthConfig CloneConfig(OAuthConfig source)
        {
            if (source == null)
                return null;

            return new OAuthConfig
            {
                ClientId = source.ClientId,
                AuthorizationEndpoint = source.AuthorizationEndpoint,
                TokenEndpoint = source.TokenEndpoint,
                RedirectUri = source.RedirectUri,
                Scopes = source.Scopes != null ? (string[])source.Scopes.Clone() : Array.Empty<string>(),
                UsePkce = source.UsePkce,
                UseOidcDiscovery = source.UseOidcDiscovery,
                AllowInsecureEndpointsForDevelopment = source.AllowInsecureEndpointsForDevelopment,
                AllowEmptyScopes = source.AllowEmptyScopes,
                Issuer = source.Issuer
            };
        }

        private static string GetString(IReadOnlyDictionary<string, object> data, string key)
        {
            if (!data.TryGetValue(key, out var value) || value == null)
                return null;
            return value.ToString();
        }

        private static int GetNumber(IReadOnlyDictionary<string, object> data, string key, int fallback)
        {
            if (!data.TryGetValue(key, out var value) || value == null)
                return fallback;

            if (value is int intValue)
                return intValue;
            if (value is long longValue)
                return (int)Math.Min(int.MaxValue, Math.Max(0, longValue));
            if (value is double doubleValue)
                return (int)Math.Max(0, Math.Round(doubleValue));

            if (int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;

            return fallback;
        }

        private static Uri CreateUriIfPresent(IReadOnlyDictionary<string, object> data, string key)
        {
            var value = GetString(data, key);
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null;
        }

        private static void ValidateOidcTokenPresence(OAuthConfig config, OAuthToken token)
        {
            if (config == null || token == null)
                return;

            if (!ContainsScope(config.Scopes, "openid"))
                return;

            if (string.IsNullOrWhiteSpace(token.IdToken))
                throw InvalidTokenResponse("id_token is required for openid scope.");
        }

        private static void ThrowIfRedirect(UHttpResponse response, string endpointName)
        {
            var status = (int)response.StatusCode;
            if (status < 300 || status >= 400)
                return;

            throw new UHttpException(new UHttpError(
                UHttpErrorType.HttpError,
                $"The {endpointName} answered with redirect status {status}; OAuth token and discovery " +
                "requests do not follow redirects.",
                statusCode: response.StatusCode));
        }

        // The issuer the discovery URL was built from, without its terminating "/" (OpenID Connect
        // Discovery 1.0 section 4.1 appends the suffix; RFC 8414 section 3.1 inserts it after the
        // host). Built from the original string: no URI normalization (#755). Null when the URL is
        // not a well-known URL.
        private static string BuildExpectedIssuer(Uri discoveryEndpoint)
        {
            if (discoveryEndpoint == null || !discoveryEndpoint.IsAbsoluteUri)
                return null;

            var url = discoveryEndpoint.OriginalString.Trim();
            var queryOrFragment = url.IndexOfAny(QueryOrFragmentStart);
            if (queryOrFragment >= 0)
                url = url.Substring(0, queryOrFragment);

            var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd <= 0)
                return null;

            var pathStart = url.IndexOf('/', schemeEnd + 3);
            var authority = pathStart < 0 ? url : url.Substring(0, pathStart);
            var path = pathStart < 0 ? string.Empty : url.Substring(pathStart);

            if (path.EndsWith(OidcWellKnownSuffix, StringComparison.Ordinal))
                return authority + path.Substring(0, path.Length - OidcWellKnownSuffix.Length);

            if (!path.StartsWith(WellKnownPrefix, StringComparison.Ordinal))
                return null;

            var afterPrefix = path.Substring(WellKnownPrefix.Length);
            var suffixEnd = afterPrefix.IndexOf('/');
            var suffix = suffixEnd < 0 ? afterPrefix : afterPrefix.Substring(0, suffixEnd);
            if (suffix.Length == 0)
                return null;

            return authority + (suffixEnd < 0 ? string.Empty : afterPrefix.Substring(suffixEnd));
        }

        // OpenID Connect Discovery 1.0 sections 3 and 4.3, RFC 8414 section 3.3: the issuer is
        // required, is an https URL, and is identical to the issuer the discovery URL was built from.
        // The construction removes a terminating "/", so that issuer is expected with or without it;
        // anything else (case, default port, percent-encoding, a query) is a mismatch.
        private static Uri ValidateDiscoveredIssuer(
            Uri discoveryEndpoint,
            string expectedIssuer,
            IReadOnlyDictionary<string, object> data)
        {
            if (!data.TryGetValue("issuer", out var value) || !(value is string issuer) || issuer.Length == 0)
                throw new InvalidOperationException("OIDC discovery document has no issuer.");

            if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri))
                throw new InvalidOperationException("OIDC discovery issuer is not an absolute URL.");

            var isHttps = string.Equals(issuerUri.Scheme, "https", StringComparison.Ordinal);
            var isLoopbackHttp = string.Equals(issuerUri.Scheme, "http", StringComparison.Ordinal) &&
                                 OAuthConfig.IsLocalhostUri(issuerUri) &&
                                 OAuthConfig.IsLocalhostUri(discoveryEndpoint);
            if (!isHttps && !isLoopbackHttp)
                throw new InvalidOperationException("OIDC discovery issuer must be an https URL.");

            if (!string.Equals(issuer, expectedIssuer, StringComparison.Ordinal) &&
                !string.Equals(issuer, expectedIssuer + "/", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "OIDC discovery issuer mismatch: the document's issuer is not identical to the issuer of the discovery URL.");
            }

            return issuerUri;
        }

        // OpenID Connect Core 1.0 section 3.1.3.7 checks that need no key (#754), for the code
        // exchange and a refresh (#1389). The signature is not verified: the token came straight from
        // the token endpoint over TLS (same section). Returns the claims.
        private Dictionary<string, object> ValidateIdTokenClaims(OAuthConfig config, string expectedNonce, string idToken)
        {
            var claims = DecodeJwtPayload(idToken);
            var clientId = config.ClientId;

            if (!claims.TryGetValue("iss", out var issValue) || !(issValue is string iss) || iss.Length == 0)
                throw InvalidTokenResponse("id_token has no iss claim.");
            var expectedIssuer = config.Issuer;
            if (!string.IsNullOrEmpty(expectedIssuer) && !string.Equals(iss, expectedIssuer, StringComparison.Ordinal))
                throw InvalidTokenResponse("id_token iss does not match the configured issuer.");

            if (!AudienceContains(claims, clientId))
                throw InvalidTokenResponse("id_token aud does not contain the client_id.");
            if (claims.TryGetValue("azp", out var azp) && azp != null &&
                !(azp is string azpString && string.Equals(azpString, clientId, StringComparison.Ordinal)))
            {
                throw InvalidTokenResponse("id_token azp is not the client_id.");
            }

            if (!TryGetNumericDate(claims, "exp", out var exp))
                throw InvalidTokenResponse("id_token has no numeric exp claim.");
            var now = (_utcNow() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            if (now >= exp + IdTokenExpiryLeewaySeconds)
                throw InvalidTokenResponse("id_token is expired.");

            if (!string.IsNullOrEmpty(expectedNonce) &&
                !(claims.TryGetValue("nonce", out var nonce) && nonce is string nonceString &&
                  string.Equals(nonceString, expectedNonce, StringComparison.Ordinal)))
            {
                throw InvalidTokenResponse("id_token nonce does not match the authorization request.");
            }

            return claims;
        }

        // OpenID Connect Core 1.0 section 12.2 (#1389): a refreshed ID token passes the section
        // 3.1.3.7 checks (no nonce is expected) and keeps the iss, sub and aud of the ID token it
        // replaces; its iat is not older, a present auth_time is unchanged, and a present nonce equals
        // the original one. Without a stored ID token only the base checks apply.
        private void ValidateRefreshedIdToken(OAuthConfig config, OAuthToken previous, string idToken)
        {
            var claims = ValidateIdTokenClaims(config, expectedNonce: null, idToken);
            if (previous == null || string.IsNullOrEmpty(previous.IdToken))
                return;

            var original = DecodeJwtPayload(previous.IdToken);
            if (!SameStringClaim(claims, original, "iss"))
                throw InvalidTokenResponse("id_token iss differs from the ID token it replaces.");
            if (!SameStringClaim(claims, original, "sub"))
                throw InvalidTokenResponse("id_token sub differs from the ID token it replaces.");
            if (!SameAudience(claims, original))
                throw InvalidTokenResponse("id_token aud differs from the ID token it replaces.");

            if (TryGetNumericDate(claims, "iat", out var iat) &&
                TryGetNumericDate(original, "iat", out var originalIat) && iat < originalIat)
            {
                throw InvalidTokenResponse("id_token iat is older than the ID token it replaces.");
            }

            if (claims.ContainsKey("auth_time") && original.ContainsKey("auth_time") &&
                !(TryGetNumericDate(claims, "auth_time", out var authTime) &&
                  TryGetNumericDate(original, "auth_time", out var originalAuthTime) &&
                  authTime == originalAuthTime))
            {
                throw InvalidTokenResponse("id_token auth_time differs from the ID token it replaces.");
            }

            if (claims.TryGetValue("nonce", out var nonce) && nonce != null && !SameStringClaim(claims, original, "nonce"))
                throw InvalidTokenResponse("id_token nonce differs from the ID token it replaces.");
        }

        // Equal when both are absent (or null) or both are the same string.
        private static bool SameStringClaim(
            IReadOnlyDictionary<string, object> claims,
            IReadOnlyDictionary<string, object> original,
            string name)
        {
            claims.TryGetValue(name, out var value);
            original.TryGetValue(name, out var originalValue);
            if (value == null && originalValue == null)
                return true;

            return value is string text && originalValue is string originalText &&
                   string.Equals(text, originalText, StringComparison.Ordinal);
        }

        // aud is a string or an array of strings (RFC 7519 section 4.1.3); compared as sets.
        private static bool SameAudience(IReadOnlyDictionary<string, object> claims, IReadOnlyDictionary<string, object> original)
        {
            var audience = AudienceSet(claims);
            var originalAudience = AudienceSet(original);
            return audience != null && originalAudience != null && audience.SetEquals(originalAudience);
        }

        private static HashSet<string> AudienceSet(IReadOnlyDictionary<string, object> claims)
        {
            if (!claims.TryGetValue("aud", out var aud) || aud == null)
                return null;

            var set = new HashSet<string>(StringComparer.Ordinal);
            if (aud is string single)
            {
                set.Add(single);
                return set;
            }

            if (!(aud is List<object> list))
                return null;

            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i] is string entry))
                    return null;
                set.Add(entry);
            }

            return set;
        }

        // The claims of a JWS compact serialization (header.payload.signature), base64url payload.
        // Messages never include the token.
        private static Dictionary<string, object> DecodeJwtPayload(string jwt)
        {
            var firstDot = jwt.IndexOf('.');
            var secondDot = firstDot < 0 ? -1 : jwt.IndexOf('.', firstDot + 1);
            if (firstDot <= 0 || secondDot < 0 || jwt.IndexOf('.', secondDot + 1) >= 0)
                throw InvalidTokenResponse("id_token is not a signed JWT (JWS compact serialization).");

            var payload = jwt.Substring(firstDot + 1, secondDot - firstDot - 1)
                .Replace('-', '+')
                .Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
                case 1: throw InvalidTokenResponse("id_token payload is not valid base64url.");
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(payload);
            }
            catch (FormatException)
            {
                throw InvalidTokenResponse("id_token payload is not valid base64url.");
            }

            return ParseJsonObject(Encoding.UTF8.GetString(bytes), "id_token payload");
        }

        private static bool AudienceContains(IReadOnlyDictionary<string, object> claims, string clientId)
        {
            if (!claims.TryGetValue("aud", out var aud) || aud == null)
                return false;
            if (aud is string single)
                return string.Equals(single, clientId, StringComparison.Ordinal);
            if (aud is List<object> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is string entry && string.Equals(entry, clientId, StringComparison.Ordinal))
                        return true;
                }
            }

            return false;
        }

        private static bool TryGetNumericDate(IReadOnlyDictionary<string, object> claims, string key, out double seconds)
        {
            seconds = 0;
            if (!claims.TryGetValue(key, out var value))
                return false;

            switch (value)
            {
                case int i: seconds = i; break;
                case long l: seconds = l; break;
                case double d: seconds = d; break;
                case float f: seconds = f; break;
                case decimal m: seconds = (double)m; break;
                default: return false;
            }

            return !double.IsNaN(seconds) && !double.IsInfinity(seconds);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(OAuthClient));
        }
    }
}
