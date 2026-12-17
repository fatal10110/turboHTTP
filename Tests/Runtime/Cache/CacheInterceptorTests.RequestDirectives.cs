using System;
using System.Globalization;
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
    // RFC 9111 Cache-Control parsing (#458), request directives (#474), variant selection (#479), heuristic freshness
    // (#484), hop-by-hop stripping order (#481) and the caller Host header (#467).
    public partial class CacheInterceptorTests
    {
        // ---- #458: Cache-Control parsing (RFC 9111 sections 4.2.1 and 5.2) ----

        [Test]
        public void Directives_CommaInsideQuotedString_DoesNotSplitDirective()
        {
            AssertAsync.Run(async () =>
            {
                // The max-age=0 inside the quoted extension argument is not a directive; max-age=60 applies.
                var fixture = new DirectiveFixture(call => Respond(
                    200, "body-" + call, "Cache-Control", "max-age=60, ext=\"a, max-age=0, b\""));
                await fixture.SendAsync("/quoted");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/quoted");
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void Directives_QuotedPrivateArgument_IsPrivateNotNoStore()
        {
            AssertAsync.Run(async () =>
            {
                // private="a, no-store, b" names fields; it is the private directive (a private cache may store it).
                var fixture = new DirectiveFixture(call => Respond(
                    200, "body-" + call, "Cache-Control", "private=\"a, no-store, b\", max-age=60"));
                await fixture.SendAsync("/quoted-private");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/quoted-private");
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void Directives_QuotedMaxAgeArgument_IsAccepted()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(200, "body-" + call, "Cache-Control", "max-age=\"60\""));
                await fixture.SendAsync("/quoted-max-age");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/quoted-max-age");
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"), "Recipients accept both argument forms (RFC 9111 5.2).");
            });
        }

        [Test]
        public void Directives_DuplicateMaxAge_FirstOccurrenceWins()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(200, "body-" + call, "Cache-Control", "max-age=60, max-age=0"));
                await fixture.SendAsync("/duplicate");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/duplicate");
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void Directives_DuplicateMaxAgeAcrossFieldLines_FirstOccurrenceWins()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call =>
                {
                    var response = Respond(200, "body-" + call, "Cache-Control", "max-age=60");
                    response.Headers.Add("Cache-Control", "max-age=0");
                    return response;
                });
                await fixture.SendAsync("/duplicate-lines");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/duplicate-lines");
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"));
            });
        }

        [Test]
        public void Directives_InvalidMaxAge_IsStale_DoesNotFallBackToExpires()
        {
            AssertAsync.Run(async () =>
            {
                DirectiveFixture fixture = null;
                fixture = new DirectiveFixture(call => Respond(
                    200,
                    "body-" + call,
                    "Cache-Control", "max-age=soon",
                    "Date", Http(fixture.Clock.Read()),
                    "Expires", Http(fixture.Clock.Read().AddHours(1))));
                await fixture.SendAsync("/invalid-max-age");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/invalid-max-age");
                Assert.AreNotEqual("HIT", second.Headers.Get("X-Cache"), "Invalid freshness information is stale (RFC 9111 4.2.1).");
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        // ---- #474: request directives (RFC 9111 section 5.2.1) ----

        [Test]
        public void RequestMaxAgeZero_AgedEntry_IsValidated()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(
                    200, "body-" + call, "Cache-Control", "max-age=60", "ETag", "\"v1\""));
                await fixture.SendAsync("/max-age-zero");
                await fixture.DrainAsync();
                fixture.Advance(TimeSpan.FromSeconds(1));

                using var reload = await fixture.SendAsync("/max-age-zero", "Cache-Control", "max-age=0");
                Assert.AreNotEqual("HIT", reload.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
                Assert.AreEqual("\"v1\"", fixture.LastRequest.Headers.Get("If-None-Match"), "The stored response is validated.");
            });
        }

        [Test]
        public void RequestMaxAge_SmallerThanAge_GoesToNetwork_LargerIsHit()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(200, "body-" + call, "Cache-Control", "max-age=60"));
                await fixture.SendAsync("/max-age");
                await fixture.DrainAsync();
                fixture.Advance(TimeSpan.FromSeconds(10));

                using (var hit = await fixture.SendAsync("/max-age", "Cache-Control", "max-age=30"))
                {
                    Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"));
                    Assert.AreEqual(1, fixture.Transport.RequestCount);
                }

                using var tooOld = await fixture.SendAsync("/max-age", "Cache-Control", "max-age=5");
                Assert.AreNotEqual("HIT", tooOld.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
                Assert.AreEqual("body-2", tooOld.GetBodyAsString());
            });
        }

        [Test]
        public void RequestMinFresh_LargerThanRemainingFreshness_GoesToNetwork()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(200, "body-" + call, "Cache-Control", "max-age=60"));
                await fixture.SendAsync("/min-fresh");
                await fixture.DrainAsync();
                fixture.Advance(TimeSpan.FromSeconds(50));

                using (var hit = await fixture.SendAsync("/min-fresh", "Cache-Control", "min-fresh=5"))
                    Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"));

                using var miss = await fixture.SendAsync("/min-fresh", "Cache-Control", "min-fresh=20");
                Assert.AreNotEqual("HIT", miss.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [TestCase("max-age=3600")]
        [TestCase("min-fresh=0")]
        public void RequestFreshnessLimit_SkipsStaleWhileRevalidate(string requestDirective)
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(
                    200, "body-" + call, "Cache-Control", "max-age=10, stale-while-revalidate=600", "ETag", "\"v1\""));
                await fixture.SendAsync("/swr-limit");
                await fixture.DrainAsync();
                fixture.Advance(TimeSpan.FromSeconds(20));

                using var response = await fixture.SendAsync("/swr-limit", "Cache-Control", requestDirective);
                Assert.AreNotEqual("STALE", response.Headers.Get("X-Cache"));
                Assert.AreEqual(0, fixture.Cache.BackgroundRevalidationCount);
                Assert.AreEqual(2, fixture.Transport.RequestCount, "The stale entry is validated in the foreground.");
            });
        }

        [Test]
        public void RequestOnlyIfCached_Miss_Returns504WithoutNetwork()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(200, "body-" + call, "Cache-Control", "max-age=60"));

                using var response = await fixture.SendAsync("/only-if-cached", "Cache-Control", "only-if-cached");
                Assert.AreEqual(HttpStatusCode.GatewayTimeout, response.StatusCode);
                Assert.AreEqual(0, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void RequestOnlyIfCached_FreshEntryIsHit_StaleEntryIs504()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(
                    200, "body-" + call, "Cache-Control", "max-age=60", "ETag", "\"v1\""));
                await fixture.SendAsync("/only-if-cached-entry");
                await fixture.DrainAsync();

                using (var hit = await fixture.SendAsync("/only-if-cached-entry", "Cache-Control", "only-if-cached"))
                {
                    Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"));
                    Assert.AreEqual("body-1", hit.GetBodyAsString());
                }

                fixture.Advance(TimeSpan.FromSeconds(120));
                using var stale = await fixture.SendAsync("/only-if-cached-entry", "Cache-Control", "only-if-cached");
                Assert.AreEqual(HttpStatusCode.GatewayTimeout, stale.StatusCode);
                Assert.AreEqual(1, fixture.Transport.RequestCount, "only-if-cached never revalidates over the network.");
            });
        }

        // ---- #479: the most recent matching response is used (RFC 9111 section 4.1) ----

        [Test]
        public void Variants_ForcedReloadStoresNewVary_LaterRequestGetsNewVariant_OldSignatureRemoved()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(LanguageResponse);
                using (await fixture.SendAsync("/language", "Accept-Language", "en"))
                {
                }

                await fixture.DrainAsync();
                fixture.Advance(TimeSpan.FromSeconds(2));
                using (await fixture.SendAsync("/language", "Accept-Language", "de", "Cache-Control", "no-cache"))
                {
                }

                await fixture.DrainAsync();
                using (var german = await fixture.SendAsync("/language", "Accept-Language", "de"))
                {
                    Assert.AreEqual("HIT", german.Headers.Get("X-Cache"));
                    Assert.AreEqual("german", german.GetBodyAsString());
                }

                // The unvaried English entry was superseded by the Vary: Accept-Language store and removed.
                using var english = await fixture.SendAsync("/language", "Accept-Language", "en");
                Assert.AreNotEqual("HIT", english.Headers.Get("X-Cache"));
                Assert.AreEqual(3, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void Variants_SeveralMatchingEntries_MostRecentByDateWins()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new RemoveFailingStorage();
                var fixture = new DirectiveFixture(LanguageResponse, storage);
                using (await fixture.SendAsync("/language-recent", "Accept-Language", "en"))
                {
                }

                await fixture.DrainAsync();
                // The superseded English entry cannot be removed, so both responses match the German request.
                storage.FailRemoves = true;
                fixture.Advance(TimeSpan.FromSeconds(2));
                using (await fixture.SendAsync("/language-recent", "Accept-Language", "de", "Cache-Control", "no-cache"))
                {
                }

                await fixture.DrainAsync();
                using var german = await fixture.SendAsync("/language-recent", "Accept-Language", "de");
                Assert.AreEqual("HIT", german.Headers.Get("X-Cache"));
                Assert.AreEqual("german", german.GetBodyAsString());
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        // ---- #484: heuristic freshness (RFC 9111 section 4.2.2) ----

        [Test]
        public void Heuristic_EnabledAlone_StoresLastModifiedResponse_ForTenPercentOfItsAge()
        {
            AssertAsync.Run(async () =>
            {
                DirectiveFixture fixture = null;
                fixture = new DirectiveFixture(
                    call => Respond(
                        200,
                        "body-" + call,
                        "Date", Http(fixture.Clock.Read()),
                        "Last-Modified", Http(fixture.Clock.Read().AddSeconds(-100))),
                    policy: new CachePolicy { EnableHeuristicFreshness = true, HeuristicFreshnessLifetime = TimeSpan.FromHours(1) });
                await fixture.SendAsync("/heuristic");
                await fixture.DrainAsync();

                fixture.Advance(TimeSpan.FromSeconds(9));
                using (var hit = await fixture.SendAsync("/heuristic"))
                    Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"), "(Date - Last-Modified) / 10 = 10 s of freshness.");

                fixture.Advance(TimeSpan.FromSeconds(2));
                using var stale = await fixture.SendAsync("/heuristic");
                Assert.AreNotEqual("HIT", stale.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void Heuristic_LifetimeIsCappedByHeuristicFreshnessLifetime()
        {
            AssertAsync.Run(async () =>
            {
                DirectiveFixture fixture = null;
                fixture = new DirectiveFixture(
                    call => Respond(
                        200,
                        "body-" + call,
                        "Date", Http(fixture.Clock.Read()),
                        "Last-Modified", Http(fixture.Clock.Read().AddDays(-10))),
                    policy: new CachePolicy { EnableHeuristicFreshness = true, HeuristicFreshnessLifetime = TimeSpan.FromMinutes(1) });
                await fixture.SendAsync("/heuristic-cap");
                await fixture.DrainAsync();

                fixture.Advance(TimeSpan.FromSeconds(59));
                using (var hit = await fixture.SendAsync("/heuristic-cap"))
                    Assert.AreEqual("HIT", hit.Headers.Get("X-Cache"));

                fixture.Advance(TimeSpan.FromSeconds(2));
                using var stale = await fixture.SendAsync("/heuristic-cap");
                Assert.AreNotEqual("HIT", stale.Headers.Get("X-Cache"));
            });
        }

        [Test]
        public void Heuristic_NotHeuristicallyCacheableStatus_IsNeverServedFresh()
        {
            AssertAsync.Run(async () =>
            {
                DirectiveFixture fixture = null;
                fixture = new DirectiveFixture(
                    call => Respond(
                        202,
                        "body-" + call,
                        "Date", Http(fixture.Clock.Read()),
                        "Last-Modified", Http(fixture.Clock.Read().AddDays(-10))),
                    policy: new CachePolicy { EnableHeuristicFreshness = true, DoNotCacheWithoutFreshness = false });
                await fixture.SendAsync("/heuristic-202");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/heuristic-202");
                Assert.AreNotEqual("HIT", second.Headers.Get("X-Cache"), "202 is not heuristically cacheable (RFC 9110 15.1).");
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        // ---- #481: Connection-named fields are evaluated before they leave the stored copy ----

        [Test]
        public void HopByHop_ConnectionNamedNoStore_IsNotStored()
        {
            AssertAsync.Run(async () =>
            {
                DirectiveFixture fixture = null;
                fixture = new DirectiveFixture(call => Respond(
                    200,
                    "body-" + call,
                    "Connection", "Cache-Control",
                    "Cache-Control", "no-store",
                    "Date", Http(fixture.Clock.Read()),
                    "Expires", Http(fixture.Clock.Read().AddHours(1))));
                await fixture.SendAsync("/hop-no-store");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/hop-no-store");
                Assert.AreNotEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void HopByHop_ConnectionNamedSetCookie_IsNotStored()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(call => Respond(
                    200,
                    "body-" + call,
                    "Connection", "Set-Cookie",
                    "Set-Cookie", "session=secret",
                    "Cache-Control", "max-age=60"));
                await fixture.SendAsync("/hop-set-cookie");
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/hop-set-cookie");
                Assert.AreNotEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [Test]
        public void HopByHop_NotModifiedWithConnectionNamedNoStore_IsNotMerged()
        {
            AssertAsync.Run(async () =>
            {
                DirectiveFixture fixture = null;
                fixture = new DirectiveFixture(call => call == 1
                    ? Respond(200, "body-1", "Cache-Control", "max-age=0", "ETag", "\"v1\"")
                    : Respond(
                        304,
                        string.Empty,
                        "ETag", "\"v1\"",
                        "Connection", "Cache-Control",
                        "Cache-Control", "no-store",
                        "Date", Http(fixture.Clock.Read()),
                        "Expires", Http(fixture.Clock.Read().AddHours(1))));
                await fixture.SendAsync("/hop-304");
                await fixture.DrainAsync();
                fixture.Advance(TimeSpan.FromSeconds(1));

                using (await fixture.SendAsync("/hop-304"))
                {
                }

                await fixture.DrainAsync();
                using var third = await fixture.SendAsync("/hop-304");
                Assert.AreNotEqual("HIT", third.Headers.Get("X-Cache"), "The 304's no-store keeps it out of storage.");
                Assert.AreEqual(3, fixture.Transport.RequestCount);
            });
        }

        // ---- #467: a caller Host header that differs from the URI authority ----

        [Test]
        public void Host_DifferentVirtualHostsThroughOneUri_DoNotShareEntries()
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(
                    call => Respond(200, "body-" + call, "Cache-Control", "max-age=60"),
                    baseUri: new Uri("http://10.0.0.5"));
                using (var first = await fixture.SendAsync("/config", "Host", "a.example"))
                    Assert.AreEqual("body-1", first.GetBodyAsString());

                await fixture.DrainAsync();
                using var second = await fixture.SendAsync("/config", "Host", "b.example");
                Assert.AreNotEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual("body-2", second.GetBodyAsString());
                Assert.AreEqual(2, fixture.Transport.RequestCount);
            });
        }

        [TestCase("10.0.0.5")]
        [TestCase("10.0.0.5:80")]
        public void Host_MatchingUriAuthority_IsCached(string host)
        {
            AssertAsync.Run(async () =>
            {
                var fixture = new DirectiveFixture(
                    call => Respond(200, "body-" + call, "Cache-Control", "max-age=60"),
                    baseUri: new Uri("http://10.0.0.5"));
                await fixture.SendAsync("/config", "Host", host);
                await fixture.DrainAsync();

                using var second = await fixture.SendAsync("/config", "Host", host);
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual(1, fixture.Transport.RequestCount);
            });
        }

        // ---- helpers ----

        private static DirectiveResponse LanguageResponse(int call, UHttpRequest request)
        {
            return string.Equals(request.Headers.Get("Accept-Language"), "de", StringComparison.Ordinal)
                ? Respond(200, "german", "Cache-Control", "max-age=600", "Vary", "Accept-Language")
                : Respond(200, "english", "Cache-Control", "max-age=600");
        }

        private static DirectiveResponse Respond(int status, string body, params string[] headerPairs)
        {
            var response = new DirectiveResponse(status, body);
            for (int i = 0; i < headerPairs.Length; i += 2)
                response.Headers.Add(headerPairs[i], headerPairs[i + 1]);

            return response;
        }

        private sealed class DirectiveResponse
        {
            internal DirectiveResponse(int status, string body)
            {
                Status = status;
                Body = body;
            }

            internal int Status { get; }

            internal string Body { get; }

            internal HttpHeaders Headers { get; } = new HttpHeaders();
        }

        private static string Http(DateTime utc)
        {
            return utc.ToString("r", CultureInfo.InvariantCulture);
        }

        private sealed class DirectiveFixture
        {
            private readonly Uri _baseUri;
            private UHttpRequest _lastRequest;

            internal DirectiveFixture(
                Func<int, DirectiveResponse> respond,
                ICacheStorage storage = null,
                CachePolicy policy = null,
                Uri baseUri = null)
                : this((call, request) => respond(call), storage, policy, baseUri)
            {
            }

            internal DirectiveFixture(
                Func<int, UHttpRequest, DirectiveResponse> respond,
                ICacheStorage storage = null,
                CachePolicy policy = null,
                Uri baseUri = null)
            {
                _baseUri = baseUri ?? new Uri("https://example.test");
                Clock = new TestClock(WholeSecondsUtcNow());
                policy ??= new CachePolicy();
                policy.Storage = storage ?? new MemoryCacheStorage(maxEntries: 1000);
                Cache = new CacheInterceptor(policy) { UtcNowProvider = Clock.Read };
                var calls = 0;
                Transport = new MockTransport((req, ctx, ct) =>
                {
                    Interlocked.Exchange(ref _lastRequest, req);
                    var response = respond(Interlocked.Increment(ref calls), req);
                    return Task.FromResult(new UHttpResponse(
                        (HttpStatusCode)response.Status,
                        response.Headers,
                        Encoding.UTF8.GetBytes(response.Body),
                        TimeSpan.Zero,
                        req));
                });
                Pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { Cache }, Transport);
            }

            internal TestClock Clock { get; }

            internal CacheInterceptor Cache { get; }

            internal MockTransport Transport { get; }

            internal TestInterceptorPipeline Pipeline { get; }

            internal UHttpRequest LastRequest => Volatile.Read(ref _lastRequest);

            internal void Advance(TimeSpan by)
            {
                Clock.Set(Clock.Read() + by);
            }

            internal Task<UHttpResponse> SendAsync(string path, params string[] headerPairs)
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri(_baseUri, path));
                for (int i = 0; i < headerPairs.Length; i += 2)
                    request.Headers.Set(headerPairs[i], headerPairs[i + 1]);

                return Pipeline.ExecuteAsync(request, new RequestContext(request));
            }

            internal Task DrainAsync()
            {
                return WaitUntilAsync(
                    () => Task.FromResult(Cache.PendingMutationCount == 0),
                    TimeSpan.FromSeconds(10),
                    "Cache storage mutations did not drain.");
            }
        }

        // MemoryCacheStorage whose removals fail while FailRemoves is set.
        private sealed class RemoveFailingStorage : ICacheStorage
        {
            private readonly MemoryCacheStorage _inner = new MemoryCacheStorage(maxEntries: 1000);
            private int _failRemoves;

            internal bool FailRemoves
            {
                get => Volatile.Read(ref _failRemoves) != 0;
                set => Volatile.Write(ref _failRemoves, value ? 1 : 0);
            }

            public Task<CacheEntry> GetAsync(string key, CancellationToken cancellationToken = default)
                => _inner.GetAsync(key, cancellationToken);

            public Task SetAsync(string key, CacheEntry entry, CancellationToken cancellationToken = default)
                => _inner.SetAsync(key, entry, cancellationToken);

            public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            {
                if (FailRemoves)
                    return Task.FromException(new InvalidOperationException("remove failed"));

                return _inner.RemoveAsync(key, cancellationToken);
            }

            public Task ClearAsync(CancellationToken cancellationToken = default)
                => _inner.ClearAsync(cancellationToken);

            public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
                => _inner.GetCountAsync(cancellationToken);

            public Task<long> GetSizeAsync(CancellationToken cancellationToken = default)
                => _inner.GetSizeAsync(cancellationToken);
        }
    }
}
