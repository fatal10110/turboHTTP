using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary><see cref="RequestMetadataKeys.SkipAuth"/> with the built-in auth interceptor (#793).</summary>
    [TestFixture]
    public class SkipAuthTests
    {
        private const string TokenUrl = "https://example.test/token";

        [Test]
        public void True_SendsNoCredential_AndDoesNotAskTheProvider()
        {
            AssertAsync.Run(async () =>
            {
                var provider = new DelegateTokenProvider(_ => Task.FromResult("secret-token"));
                var sent = new List<string>();
                using var client = CreateClient(provider, sent);

                await SendAsync(client.Get(PublicApiClient.Url).WithMetadata(RequestMetadataKeys.SkipAuth, true));

                CollectionAssert.AreEqual(new[] { PublicApiClient.Url + " -" }, sent);
                Assert.AreEqual(0, provider.Calls);
            });
        }

        [TestCase(null)]
        [TestCase(false)]
        [TestCase("true")]
        [TestCase(1)]
        public void AnyOtherValue_KeepsTheCredential(object value)
        {
            AssertAsync.Run(async () =>
            {
                var provider = new DelegateTokenProvider(_ => Task.FromResult("secret-token"));
                var sent = new List<string>();
                using var client = CreateClient(provider, sent);

                await SendAsync(client.Get(PublicApiClient.Url).WithMetadata(RequestMetadataKeys.SkipAuth, value));

                CollectionAssert.AreEqual(new[] { PublicApiClient.Url + " Bearer secret-token" }, sent);
                Assert.AreEqual(1, provider.Calls);
            });
        }

        [Test]
        public void True_LeavesTheCallersOwnHeader()
        {
            AssertAsync.Run(async () =>
            {
                // OverrideExistingAuthorization makes the skip, not the existing header, decide.
                var provider = new DelegateTokenProvider(_ => Task.FromResult("secret-token"));
                var sent = new List<string>();
                using var client = CreateClient(
                    provider, sent, new AuthInterceptorOptions { OverrideExistingAuthorization = true });

                await SendAsync(client.Get(PublicApiClient.Url)
                    .WithHeader("Authorization", "Basic own")
                    .WithMetadata(RequestMetadataKeys.SkipAuth, true));

                CollectionAssert.AreEqual(new[] { PublicApiClient.Url + " Basic own" }, sent);
                Assert.AreEqual(0, provider.Calls);
            });
        }

        [Test]
        public void ProviderThatUsesTheSameClient_IsNotAskedAgain()
        {
            AssertAsync.Run(async () =>
            {
                UHttpClient client = null;
                DelegateTokenProvider provider = null;
                provider = new DelegateTokenProvider(async ct =>
                {
                    if (provider.Calls > 1)
                        throw new InvalidOperationException("the token request asked the provider again");
                    using var response = await client.Post(TokenUrl)
                        .WithMetadata(RequestMetadataKeys.SkipAuth, true)
                        .SendBufferedAsync(ct);
                    return "fresh-token";
                });
                var sent = new List<string>();
                using (client = CreateClient(provider, sent))
                    await SendAsync(client.Get(PublicApiClient.Url));

                CollectionAssert.AreEqual(
                    new[] { TokenUrl + " -", PublicApiClient.Url + " Bearer fresh-token" }, sent);
                Assert.AreEqual(1, provider.Calls);
            });
        }

        private static UHttpClient CreateClient(
            IAuthTokenProvider provider, List<string> sent, AuthInterceptorOptions authOptions = null)
        {
            var options = new UHttpClientOptions
            {
                Transport = new LambdaTransport(async (request, handler, context, ct) =>
                {
                    sent.Add(request.Uri.AbsoluteUri + " " + (request.Headers.Get("Authorization") ?? "-"));
                    handler.OnRequestStart(request, context);
                    await handler.OnResponseStartAsync(200, new HttpHeaders(), new ProbeResponseBody(), context);
                }),
                DisposeTransport = true
            };
            options.Interceptors.Add(new AuthInterceptor(provider, authOptions ?? new AuthInterceptorOptions()));
            return new UHttpClient(options);
        }

        private static async Task SendAsync(UHttpRequest request)
        {
            using (request)
            using (var response = await request.SendBufferedAsync())
                Assert.AreEqual(200, (int)response.StatusCode);
        }

        private sealed class DelegateTokenProvider : IAuthTokenProvider
        {
            private readonly Func<CancellationToken, Task<string>> _getToken;
            private int _calls;

            internal DelegateTokenProvider(Func<CancellationToken, Task<string>> getToken) => _getToken = getToken;

            internal int Calls => Volatile.Read(ref _calls);

            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _calls);
                return _getToken(cancellationToken);
            }
        }
    }
}
