using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// Auth token provider backed by OAuth token store + optional refresh flow.
    /// </summary>
    /// <remarks>
    /// As an <see cref="IAuthTokenInvalidator"/> it refreshes a rejected access token through
    /// <see cref="OAuthClient.ForceRefreshTokenAsync"/> when it has a refresh template.
    /// </remarks>
    public sealed class OAuthTokenProvider : IAuthTokenProvider, IAuthTokenInvalidator
    {
        private static readonly Task<string> NoToken = Task.FromResult<string>(null);

        private readonly OAuthClient _oauthClient;
        private readonly string _tokenStoreKey;
        private readonly OAuthRefreshRequest _refreshTemplate;

        /// <summary>Creates a provider for one stored token.</summary>
        /// <param name="oauthClient">The client that reads and refreshes the token; it stays owned by the caller.</param>
        /// <param name="tokenStoreKey">The token-store key of the token.</param>
        /// <param name="refreshTemplate">Used to refresh an expired token; <c>null</c> never refreshes. It is not modified; its values are read each time a refresh is needed.</param>
        /// <exception cref="ArgumentNullException"><paramref name="oauthClient"/> or <paramref name="tokenStoreKey"/> is null.</exception>
        public OAuthTokenProvider(
            OAuthClient oauthClient,
            string tokenStoreKey,
            OAuthRefreshRequest refreshTemplate = null)
        {
            _oauthClient = oauthClient ?? throw new ArgumentNullException(nameof(oauthClient));
            _tokenStoreKey = tokenStoreKey ?? throw new ArgumentNullException(nameof(tokenStoreKey));
            _refreshTemplate = refreshTemplate;
        }

        /// <summary>Returns the access token, refreshing it first when it is expired and a refresh template is set. Returns <c>null</c> when no token is stored, or when the stored token has expired and cannot be refreshed, so a stored expired access token is never sent (see <see cref="OAuthClient.GetValidTokenAsync"/>). Thread-safe.</summary>
        public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
        {
            // The client reads the template only after it found the stored token expired. A stored token that is
            // still valid, read from a store that answers synchronously, allocates nothing here (#756).
            var lookup = _oauthClient.GetValidTokenCoreAsync(_tokenStoreKey, _refreshTemplate, cancellationToken);
            return lookup.IsCompletedSuccessfully
                ? lookup.Result?.AccessTokenTask ?? NoToken
                : AwaitAccessTokenAsync(lookup);
        }

        private static async Task<string> AwaitAccessTokenAsync(ValueTask<OAuthToken> lookup)
        {
            var token = await lookup.ConfigureAwait(false);
            return token?.AccessToken;
        }

        /// <summary>
        /// Refreshes the stored token through the token endpoint when its access token is still
        /// <paramref name="rejectedToken"/>, and returns the current access token. Without a refresh
        /// template nothing can be refreshed: the stored access token is returned unless it has expired,
        /// in which case the result is <c>null</c>.
        /// </summary>
        /// <param name="rejectedToken">The access token the server rejected; <c>null</c> or empty
        /// refreshes unconditionally.</param>
        /// <param name="cancellationToken">Cancels this wait; a refresh shared with other callers
        /// continues.</param>
        /// <exception cref="OAuthException">The refresh failed: the refresh token is missing or was
        /// rejected (<see cref="OAuthException.ReauthorizationRequired"/> is set for a missing token and
        /// for <c>invalid_grant</c>), or the token response failed validation.</exception>
        public async Task<string> InvalidateTokenAsync(
            string rejectedToken,
            CancellationToken cancellationToken = default)
        {
            if (_refreshTemplate == null)
                return await GetTokenAsync(cancellationToken).ConfigureAwait(false);

            var token = await _oauthClient
                .ForceRefreshTokenAsync(_tokenStoreKey, CopyTemplate(), rejectedToken, cancellationToken)
                .ConfigureAwait(false);
            return token?.AccessToken;
        }

        private OAuthRefreshRequest CopyTemplate()
        {
            return new OAuthRefreshRequest
            {
                Config = _refreshTemplate.Config,
                RefreshToken = _refreshTemplate.RefreshToken,
                Scope = _refreshTemplate.Scope,
                TokenStoreKey = _refreshTemplate.TokenStoreKey
            };
        }
    }
}
