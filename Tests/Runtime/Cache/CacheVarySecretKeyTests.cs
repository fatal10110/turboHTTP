using System;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// #465: request header values a response nominates in Vary reach ICacheStorage keys, CacheEntry.Key/VaryKey and
    /// the persisted variant record only as a hash, while hits and per-value variants keep working.
    /// </summary>
    public class CacheVarySecretKeyTests
    {
        private const string ApiKeySecret = "APIKEY-SECRET-7f2";
        private const string OtherApiKeySecret = "APIKEY-OTHER-81d";
        private const string BearerSecret = "BEARER-SECRET-3a9";
        private const string CookieSecret = "COOKIE-SECRET-c40";

        [Test]
        public void VaryApiKey_StorageSeesNoSecret_AndRepeatIsAHit()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new RecordingStorage();
                var transport = new MockTransport(HttpStatusCode.OK, VaryResponseHeaders("X-Api-Key"), Encoding.UTF8.GetBytes("payload"));
                var pipeline = new TestInterceptorPipeline(
                    new[] { new CacheInterceptor(new CachePolicy { Storage = storage }) },
                    transport);

                var context = await SendAsync(pipeline, ApiKeyHeaders(ApiKeySecret));
                await SendAsync(pipeline, ApiKeyHeaders(ApiKeySecret));

                Assert.AreEqual(1, transport.RequestCount, "the second request is a cache hit");
                Assert.Greater(storage.SetCount, 0, "the response was stored");
                storage.AssertNoneContains(ApiKeySecret);
                AssertTimelineHolds(context, ApiKeySecret);
            });
        }

        [Test]
        public void VaryAuthorizationAndCookie_AllowedByPolicy_StorageSeesNoCredential()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new RecordingStorage();
                var transport = new MockTransport(
                    HttpStatusCode.OK,
                    VaryResponseHeaders("Authorization, Cookie, X-Api-Key"),
                    Encoding.UTF8.GetBytes("payload"));
                var pipeline = new TestInterceptorPipeline(
                    new[]
                    {
                        new CacheInterceptor(new CachePolicy
                        {
                            Storage = storage,
                            AllowCacheForAuthorizedRequests = true,
                            AllowVaryAuthorization = true,
                            AllowVaryCookie = true
                        })
                    },
                    transport);

                await SendAsync(pipeline, CredentialHeaders());
                await SendAsync(pipeline, CredentialHeaders());

                Assert.AreEqual(1, transport.RequestCount, "the second request is a cache hit");
                storage.AssertNoneContains(ApiKeySecret);
                storage.AssertNoneContains(BearerSecret);
                storage.AssertNoneContains(CookieSecret);
            });
        }

        [Test]
        public void VaryApiKey_DifferentValues_AreDifferentVariants()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new RecordingStorage();
                var transport = new MockTransport(HttpStatusCode.OK, VaryResponseHeaders("X-Api-Key"), Encoding.UTF8.GetBytes("payload"));
                var pipeline = new TestInterceptorPipeline(
                    new[] { new CacheInterceptor(new CachePolicy { Storage = storage }) },
                    transport);

                await SendAsync(pipeline, ApiKeyHeaders(ApiKeySecret));
                await SendAsync(pipeline, ApiKeyHeaders(OtherApiKeySecret));
                Assert.AreEqual(2, transport.RequestCount, "another value is another variant");

                await SendAsync(pipeline, ApiKeyHeaders(ApiKeySecret));
                await SendAsync(pipeline, ApiKeyHeaders(OtherApiKeySecret));
                Assert.AreEqual(2, transport.RequestCount, "both variants are hits");

                await SendAsync(pipeline, new HttpHeaders());
                Assert.AreEqual(3, transport.RequestCount, "an absent header is its own variant");
                storage.AssertNoneContains(ApiKeySecret);
                storage.AssertNoneContains(OtherApiKeySecret);
            });
        }

        [Test]
        public void SensitiveVaryList_CoversEveryDefaultRedactedHeader()
        {
            foreach (var name in RedactionPolicy.DefaultSensitiveHeaderNames)
                Assert.IsTrue(CacheInterceptor.IsSensitiveVaryHeader(name), name);
        }

        private static HttpHeaders VaryResponseHeaders(string vary)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", "max-age=60");
            headers.Set("Vary", vary);
            return headers;
        }

        private static HttpHeaders ApiKeyHeaders(string apiKey)
        {
            var headers = new HttpHeaders();
            headers.Set("X-Api-Key", apiKey);
            return headers;
        }

        private static HttpHeaders CredentialHeaders()
        {
            var headers = ApiKeyHeaders(ApiKeySecret);
            headers.Set("Authorization", "Bearer " + BearerSecret);
            headers.Set("Cookie", "session=" + CookieSecret);
            return headers;
        }

        private static async Task<RequestContext> SendAsync(TestInterceptorPipeline pipeline, HttpHeaders headers)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.test/items"), headers);
            var context = new RequestContext(request);
            var response = await pipeline.ExecuteAsync(request, context);
            response.Dispose();
            return context;
        }

        private static void AssertTimelineHolds(RequestContext context, string secret)
        {
            foreach (var evt in context.Timeline)
            {
                if (evt.Data == null)
                    continue;
                foreach (var pair in evt.Data)
                    Assert.That(pair.Value?.ToString() ?? string.Empty, Does.Not.Contain(secret), evt.Name + "." + pair.Key);
            }
        }

        /// <summary>Records every key and stored entry (key, VaryKey, headers, body) the interceptor hands to storage.</summary>
        internal sealed class RecordingStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage(maxEntries: 100);
            private readonly ConcurrentQueue<string> _seen = new ConcurrentQueue<string>();
            private int _setCount;

            internal int SetCount => Volatile.Read(ref _setCount);

            internal ConcurrentQueue<string> Seen => _seen;

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
            {
                _seen.Enqueue(key);
                return _inner.GetAsync(key, cancellationToken);
            }

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _setCount);
                _seen.Enqueue(key);
                if (entry != null)
                {
                    _seen.Enqueue(entry.Key);
                    _seen.Enqueue(entry.VaryKey);
                    foreach (var header in entry.Headers)
                        _seen.Enqueue(header.Key + ": " + header.Value);

                    _seen.Enqueue(Encoding.UTF8.GetString(entry.Body.ToArray()));
                }

                return _inner.SetAsync(key, entry, cancellationToken);
            }

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                _seen.Enqueue(key);
                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);

            internal void AssertNoneContains(string secret)
            {
                foreach (var value in _seen)
                    Assert.That(value ?? string.Empty, Does.Not.Contain(secret));
            }
        }
    }
}
