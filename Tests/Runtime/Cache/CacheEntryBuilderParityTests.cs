using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// Regression tests for #486: a full response and a stored response freshened by a 304 (RFC 9111 section 4.3.4)
    /// go through one storability decision and entry builder, so the same header fields give the same storage
    /// decision on both paths (RFC 9111 sections 3 and 4.1).
    /// </summary>
    [TestFixture]
    public class CacheEntryBuilderParityTests
    {
        private const string StoredETag = "\"v1\"";
        private const string BaseKey = "GET https://example.test/parity";
        private static readonly Uri Resource = new Uri("https://example.test/parity");
        private static readonly DateTime RequestTimeUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime ResponseTimeUtc = RequestTimeUtc.AddSeconds(1);

        // addedName/addedValue: a header an interceptor inside the cache added to the effective request (#495).
        [TestCase("max-age=60", null, null, null, true, true, TestName = "Parity_Fresh_Stored")]
        [TestCase("no-cache", null, null, null, true, true, TestName = "Parity_NoCacheWithValidator_Stored")]
        [TestCase("no-store, max-age=60", null, null, null, true, false, TestName = "Parity_NoStore_NotStored")]
        [TestCase("private, max-age=60", null, null, null, false, false, TestName = "Parity_PrivateDisallowed_NotStored")]
        [TestCase("private, max-age=60", null, null, null, true, true, TestName = "Parity_PrivateAllowed_Stored")]
        [TestCase("max-age=60", "*", null, null, true, false, TestName = "Parity_VaryWildcard_NotStored")]
        [TestCase("max-age=60", "Cookie", null, null, true, false, TestName = "Parity_VaryCookieDisallowed_NotStored")]
        [TestCase("max-age=60", null, "Authorization", "Bearer token", true, false, TestName = "Parity_AuthorizedEffectiveRequest_NotStored")]
        [TestCase("max-age=60", null, "Cache-Control", "no-store", true, false, TestName = "Parity_RequestNoStore_NotStored")]
        [TestCase("max-age=60", "X-User", "X-User", "alice", true, false, TestName = "Parity_VaryNominatedHeaderAddedInsideCache_NotStored")]
        [TestCase("max-age=60", "X-User", "X-Trace", "1", true, true, TestName = "Parity_HeaderNotNominatedByVary_Stored")]
        public void SameFields_GiveSameStorageDecision_OnFullResponseAndOnNotModifiedMerge(
            string cacheControl,
            string vary,
            string addedName,
            string addedValue,
            bool allowPrivate,
            bool expectedStored)
        {
            using var cache = new CacheInterceptor(new CachePolicy
            {
                Storage = new MemoryCacheStorage(),
                AllowPrivateResponses = allowPrivate
            });

            var lookupHeaders = new HttpHeaders();
            var effectiveHeaders = lookupHeaders;
            if (addedName != null)
            {
                effectiveHeaders = lookupHeaders.Clone();
                effectiveHeaders.Set(addedName, addedValue);
            }

            var fields = Fields(cacheControl, vary);

            var full = cache.PrepareEntryForStorage(
                Resource,
                effectiveHeaders,
                HttpStatusCode.OK,
                fields,
                Encoding.UTF8.GetBytes("full"),
                trailers: null,
                responseTimeUtc: ResponseTimeUtc,
                requestTimeUtc: RequestTimeUtc,
                responseUrl: null,
                baseKey: BaseKey,
                lookupRequestHeaders: ReferenceEquals(effectiveHeaders, lookupHeaders) ? null : lookupHeaders);

            var existing = StoredEntry(cache, lookupHeaders);
            var merged = cache.MergeNotModifiedEntry(
                new UHttpRequest(HttpMethod.GET, Resource, lookupHeaders),
                effectiveHeaders,
                existing,
                fields,
                BaseKey,
                RequestTimeUtc.AddSeconds(10),
                ResponseTimeUtc.AddSeconds(10));

            Assert.AreEqual(expectedStored, full.Entry != null, "Storage decision for a full 200 response.");
            Assert.AreEqual(
                full.Entry != null,
                merged.Entry != null,
                "A 304 carrying the same fields decides like the 200.");
            if (full.Entry != null)
            {
                Assert.AreEqual(full.Entry.Key, merged.Entry.Key, "Both paths store under the lookup-time key.");
                Assert.AreEqual(full.Signature, merged.Signature);
                Assert.AreEqual("stored", Encoding.UTF8.GetString(merged.Entry.Body.ToArray()), "The 304 keeps the stored body.");
            }
        }

        // End to end: the effective conditional request carries a Vary-nominated header the lookup request lacks, so
        // the freshened response is not stored under the lookup-time key; the stored body answers, the entry is removed.
        [Test]
        public void NotModified_VaryNominatedHeaderAddedInsideCache_ServesStoredBodyAndRemovesEntry()
        {
            AssertAsync.Run(async () =>
            {
                var calls = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    var call = Interlocked.Increment(ref calls);
                    var headers = call == 1
                        ? Fields("no-cache", null)
                        : Fields("max-age=60", "X-User");
                    if (call > 1)
                        Assert.AreEqual("alice", req.Headers.Get("X-User"));
                    return Task.FromResult(new UHttpResponse(
                        call == 1 ? HttpStatusCode.OK : HttpStatusCode.NotModified,
                        headers,
                        Encoding.UTF8.GetBytes(call == 1 ? "stored" : string.Empty),
                        ctx.Elapsed,
                        req));
                });
                var storage = new MemoryCacheStorage();
                using var cache = new CacheInterceptor(new CachePolicy { Storage = storage });
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { cache, new AddUserToConditionalRequests() },
                    transport);

                await SendAsync(pipeline);
                await WaitForStoredCountAsync(storage, 1);

                var answered = await SendAsync(pipeline);

                Assert.AreEqual(2, Volatile.Read(ref calls));
                Assert.AreEqual("REVALIDATED", answered.Headers.Get("X-Cache"));
                Assert.AreEqual("stored", answered.GetBodyAsString(), "The stored body answers this request.");
                Assert.AreEqual(0, await storage.GetCountAsync(), "Not stored under the key without X-User.");
            });
        }

        private static CacheEntry StoredEntry(CacheInterceptor cache, HttpHeaders lookupHeaders)
        {
            var prepared = cache.PrepareEntryForStorage(
                Resource,
                lookupHeaders,
                HttpStatusCode.OK,
                Fields("no-cache", null),
                Encoding.UTF8.GetBytes("stored"),
                trailers: null,
                responseTimeUtc: ResponseTimeUtc,
                requestTimeUtc: RequestTimeUtc,
                responseUrl: null,
                baseKey: BaseKey,
                lookupRequestHeaders: null);
            Assert.IsNotNull(prepared.Entry, "The stored response the 304 freshens.");
            return prepared.Entry;
        }

        private static HttpHeaders Fields(string cacheControl, string vary)
        {
            var headers = new HttpHeaders();
            headers.Set("Cache-Control", cacheControl);
            headers.Set("ETag", StoredETag);
            if (vary != null)
                headers.Set("Vary", vary);
            return headers;
        }

        private static Task<UHttpResponse> SendAsync(TestInterceptorPipeline pipeline)
        {
            var request = new UHttpRequest(HttpMethod.GET, Resource);
            return pipeline.ExecuteAsync(request, new RequestContext(request));
        }

        // The primed response is stored by the queued tee; wait (bounded) until it is visible before validating it.
        private static async Task WaitForStoredCountAsync(MemoryCacheStorage storage, int expected)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (await storage.GetCountAsync().ConfigureAwait(false) != expected)
            {
                if (DateTime.UtcNow >= deadline)
                    Assert.Fail("The primed response was not stored.");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        /// <summary>Adds X-User to conditional requests only, so the unconditional prime is stored without it.</summary>
        private sealed class AddUserToConditionalRequests : IHttpInterceptor
        {
            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    if (!request.Headers.Contains("If-None-Match"))
                        return next(request, handler, context, cancellationToken);

                    var copy = request.CopyWithSharedContent();
                    copy.Headers.Set("X-User", "alice");
                    context.UpdateRequest(copy);
                    return next(copy, handler, context, cancellationToken);
                };
            }
        }
    }
}
