using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Auth
{
    /// <summary>
    /// Token provider that returns a fixed token.
    /// Suitable for API keys and non-sensitive tokens that don't expire during the client's lifetime.
    /// <para><b>Security Note:</b> The token is stored as a plain <see cref="string"/> in managed memory.
    /// It will persist in memory until garbage collected and may be visible in memory dumps or crash reports.
    /// For sensitive tokens (OAuth access tokens, session tokens), prefer implementing
    /// <see cref="IAuthTokenProvider"/> with on-demand token fetching to minimize credential retention.</para>
    /// </summary>
    public sealed class StaticTokenProvider : IAuthTokenProvider
    {
        // Completed once, returned by every call.
        private readonly Task<string> _token;

        /// <summary>Creates a provider that always returns <paramref name="token"/>.</summary>
        public StaticTokenProvider(string token)
        {
            _token = Task.FromResult(token);
        }

        /// <summary>Returns the fixed token; completes synchronously. Thread-safe.</summary>
        public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
        {
            return _token;
        }
    }
}
