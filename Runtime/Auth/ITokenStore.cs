using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// Represents a storage mechanism for OAuth tokens.
    /// </summary>
    public interface ITokenStore
    {
        /// <summary> Retrieve a token by key. </summary>
        Task<OAuthToken> GetAsync(string key, CancellationToken ct);
        /// <summary> Store or update a token. </summary>
        Task SetAsync(string key, OAuthToken token, CancellationToken ct);
        /// <summary> Remove a token by key. </summary>
        Task RemoveAsync(string key, CancellationToken ct);
    }

    /// <summary>
    /// An in-memory implementation of <see cref="ITokenStore"/>.
    /// </summary>
    public sealed class InMemoryTokenStore : ITokenStore, System.IDisposable
    {
        private static readonly Task<OAuthToken> NoToken = Task.FromResult<OAuthToken>(null);

        // Each token is kept as the completed task GetAsync returns, so a read allocates nothing (#756).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<OAuthToken>> _tokens
            = new System.Collections.Concurrent.ConcurrentDictionary<string, Task<OAuthToken>>(System.StringComparer.Ordinal);

        /// <summary>Returns the token under <paramref name="key"/>, or <c>null</c>.</summary>
        public Task<OAuthToken> GetAsync(string key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return _tokens.TryGetValue(key ?? string.Empty, out var token) ? token : NoToken;
        }

        /// <summary>Stores or replaces the token; a <c>null</c> token removes it.</summary>
        public Task SetAsync(string key, OAuthToken token, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (key == null) key = string.Empty;
            if (token == null)
            {
                _tokens.TryRemove(key, out _);
            }
            else
            {
                _tokens[key] = Task.FromResult(token);
            }

            return Task.CompletedTask;
        }

        /// <summary>Removes the token; a missing key is not an error.</summary>
        public Task RemoveAsync(string key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _tokens.TryRemove(key ?? string.Empty, out _);
            return Task.CompletedTask;
        }

        /// <summary>Removes every token.</summary>
        public void Clear()
        {
            _tokens.Clear();
        }

        /// <summary>Removes every token. Idempotent.</summary>
        public void Dispose()
        {
            Clear();
        }
    }
}
