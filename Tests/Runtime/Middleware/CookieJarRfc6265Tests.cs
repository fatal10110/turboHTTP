using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// RFC 6265 storage-model regressions: disposal racing in-flight requests (#757), creation-time
    /// kept on replace (5.3 step 11.3, #761) and last-wins attribute handling (5.2.2, 5.2.3, 5.3, #766).
    /// </summary>
    [TestFixture]
    public class CookieJarRfc6265Tests
    {
        private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // The clock of the jars below; Store and Header set it to the time of the call (#1457).
        private readonly CookieTestClock _clock = new CookieTestClock(T0);

        // ---- #757: Dispose while requests run ----

        [Test]
        public void Handler_JarDisposedBeforeResponse_ForwardsResponseAndDropsCookies()
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                var inner = new RecordingHandler();
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.com/"));
                var handler = new CookieHandler(inner, jar, request.Uri);
                var headers = new HttpHeaders();
                headers.Add("Set-Cookie", "sid=1; Path=/");

                jar.Dispose();

                await handler.OnResponseStartAsync(200, headers, null, new RequestContext(request));

                Assert.AreEqual(1, inner.ResponseStarts);
                Assert.AreEqual(0, inner.Errors);
                Assert.Throws<ObjectDisposedException>(() => _ = jar.Count);
            });
        }

        [Test]
        public void Interceptor_JarDisposedWhileRequestInFlight_ResponseSucceeds()
        {
            AssertAsync.Run(async () =>
            {
                var jar = new CookieJar();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    // The owner disposes the shared jar while this request is on the wire.
                    jar.Dispose();
                    var headers = new HttpHeaders();
                    headers.Add("Set-Cookie", "sid=1; Path=/");
                    return Task.FromResult(new UHttpResponse(
                        HttpStatusCode.OK, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });

                var pipeline = new TestInterceptorPipeline(new[] { new CookieInterceptor(jar) }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.com/"));

                var response = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            });
        }

        [Test]
        public void Dispose_WhileAnotherThreadHoldsTheLock_ReturnsWithoutBlocking()
        {
            // No caller code runs under the jar's lock (#769), so the test takes the lock itself.
            var jar = new CookieJar();
            var jarLock = typeof(CookieJar).GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(jar);

            lock (jarLock)
            {
                var dispose = Task.Run(() => jar.Dispose());
                Assert.IsTrue(dispose.Wait(TimeSpan.FromSeconds(10)), "Dispose waited for the lock");
            }

            Assert.Throws<ObjectDisposedException>(() => _ = jar.Count);
            Assert.DoesNotThrow(() => jar.Dispose());
        }

        [Test]
        public void Dispose_FromInsideAStore_DoesNotThrowAndStoreCompletes()
        {
            // The public-suffix callback runs inside the store: disposing from it is a deterministic
            // stand-in for a Dispose that lands between the store's disposed check and its end.
            CookieJar jar = null;
            int disposeCalls = 0;
            jar = _clock.NewJar(isPublicSuffix: domain =>
            {
                if (Interlocked.Increment(ref disposeCalls) == 1)
                    Assert.DoesNotThrow(() => jar.Dispose());

                return false;
            });

            Assert.DoesNotThrow(() => Store(jar, "https://www.example.com/", "sid=1; Path=/", T0));
            Assert.Greater(disposeCalls, 0);
            Assert.Throws<ObjectDisposedException>(() => _ = jar.Count);
            Assert.DoesNotThrow(() => jar.Dispose());
        }

        [Test]
        public void Dispose_FromAnotherThreadWhileStoreIsInside_ReturnsWithoutBlocking()
        {
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            int calls = 0;
            var jar = _clock.NewJar(isPublicSuffix: domain =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }

                return false;
            });

            var store = Task.Run(() => Store(jar, "https://www.example.com/", "sid=1; Path=/", T0));
            try
            {
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)), "store did not reach the predicate");

                // Dispose waits for nobody, so it returns while the store is still inside.
                Assert.DoesNotThrow(() => jar.Dispose());
                Assert.IsFalse(store.IsCompleted);
            }
            finally
            {
                release.Set();
            }

            Assert.DoesNotThrow(() => AssertAsync.Wait(store));
            Assert.Throws<ObjectDisposedException>(() => Header(jar, "https://www.example.com/", T0));
        }

        // ---- #761: creation-time kept on replace ----

        [Test]
        public void ReplacedCookie_KeepsCreationTime_HeaderOrderUnchanged()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "a=1; Path=/", T0);
            Store(jar, "https://example.com/", "b=2; Path=/", T0.AddMinutes(1));
            Store(jar, "https://example.com/", "a=3; Path=/", T0.AddMinutes(2));

            Assert.AreEqual("a=3; b=2", Header(jar, "https://example.com/", T0.AddMinutes(3)));
        }

        [Test]
        public void DeletedThenRecreatedCookie_GetsNewCreationTime()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "a=1; Path=/", T0);
            Store(jar, "https://example.com/", "b=2; Path=/", T0.AddMinutes(1));
            Store(jar, "https://example.com/", "a=; Path=/; Max-Age=0", T0.AddMinutes(2));
            Store(jar, "https://example.com/", "a=4; Path=/", T0.AddMinutes(3));

            Assert.AreEqual("b=2; a=4", Header(jar, "https://example.com/", T0.AddMinutes(4)));
        }

        // ---- #766 (a): an empty or bare Domain is ignored, the cookie is host-only ----

        [TestCase("sid=1; Path=/; Domain=")]
        [TestCase("sid=1; Path=/; Domain")]
        [TestCase("sid=1; Path=/; domain=   ")]
        [TestCase("sid=1; Domain=; Path=/")]
        public void EmptyDomain_IsIgnored_CookieIsHostOnly(string setCookie)
        {
            var jar = _clock.NewJar();
            Store(jar, "https://www.example.com/", setCookie, T0);

            Assert.AreEqual("sid=1", Header(jar, "https://www.example.com/", T0));
            Assert.IsNull(Header(jar, "https://sub.www.example.com/", T0));
            Assert.IsNull(Header(jar, "https://example.com/", T0));
        }

        [Test]
        public void EmptyDomainAfterValidDomain_KeepsTheValidDomain()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://www.example.com/", "sid=1; Path=/; Domain=example.com; Domain=", T0);

            Assert.AreEqual("sid=1", Header(jar, "https://api.example.com/", T0));
        }

        // ---- #766 (b): the last Domain attribute is the one evaluated ----

        [Test]
        public void LastDomain_Wins_OverAnEarlierNonMatchingDomain()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://www.example.com/", "sid=1; Path=/; Domain=other.test; Domain=example.com", T0);

            Assert.AreEqual("sid=1", Header(jar, "https://api.example.com/", T0));
        }

        [Test]
        public void LastDomain_NonMatching_RejectsTheCookie()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://www.example.com/", "sid=1; Path=/; Domain=example.com; Domain=other.test", T0);

            Assert.AreEqual(0, jar.Count);
        }

        [Test]
        public void LastDomain_Wins_OverAnEarlierWiderDomain()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://www.example.com/", "sid=1; Path=/; Domain=example.com; Domain=www.example.com", T0);

            Assert.AreEqual("sid=1", Header(jar, "https://a.www.example.com/", T0));
            Assert.IsNull(Header(jar, "https://api.example.com/", T0));
        }

        [Test]
        public void LastPublicSuffixDomainEqualToHost_DegradesToHostOnly_AfterAnEarlierRejectedOne()
        {
            var jar = _clock.NewJar(isPublicSuffix: d => d == "tenant.example");
            Store(jar, "https://tenant.example/", "sid=1; Path=/; Domain=other.test; Domain=tenant.example", T0);

            Assert.AreEqual("sid=1", Header(jar, "https://tenant.example/", T0));
            Assert.IsNull(Header(jar, "https://a.tenant.example/", T0));
        }

        // ---- #766 (c, d): Max-Age is -?DIGIT+, last valid one wins, overflow saturates ----

        [Test]
        public void LaterValidMaxAge_OverridesEarlierDeletingMaxAge()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/", T0);
            Store(jar, "https://example.com/", "sid=2; Path=/; Max-Age=0; Max-Age=60", T0.AddSeconds(1));

            Assert.AreEqual("sid=2", Header(jar, "https://example.com/", T0.AddSeconds(30)));
            Assert.IsNull(Header(jar, "https://example.com/", T0.AddSeconds(62)));
        }

        [Test]
        public void LaterNegativeMaxAge_OverridesEarlierValidMaxAge()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/", T0);
            Store(jar, "https://example.com/", "sid=2; Path=/; Max-Age=60; Max-Age=-1", T0);

            Assert.AreEqual(0, jar.Count);
        }

        [TestCase("+5")]
        [TestCase("")]
        [TestCase("-")]
        [TestCase("--1")]
        [TestCase("5s")]
        [TestCase("1.5")]
        [TestCase("0x10")]
        [TestCase("1 0")]
        public void InvalidMaxAge_IsIgnored_EarlierValidMaxAgeStays(string invalid)
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Max-Age=60; Max-Age=" + invalid, T0);

            Assert.AreEqual("sid=1", Header(jar, "https://example.com/", T0.AddSeconds(30)));
            Assert.IsNull(Header(jar, "https://example.com/", T0.AddSeconds(61)));
        }

        [TestCase("+5")]
        [TestCase("-")]
        [TestCase("+0")]
        public void InvalidMaxAge_Alone_LeavesASessionCookie(string invalid)
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Max-Age=" + invalid, T0);

            Assert.AreEqual("sid=1", Header(jar, "https://example.com/", T0.AddDays(365)));
        }

        [Test]
        public void OverflowingMaxAge_SaturatesToTheFarFuture()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Max-Age=60; Max-Age=99999999999999999999999", T0);

            Assert.AreEqual("sid=1", Header(jar, "https://example.com/", T0.AddYears(100)));
        }

        // #1718: now is 10.5 s before the last representable time, so ten seconds fit and eleven do not.
        [TestCase("1", 1L)]
        [TestCase("10", 10L)]
        [TestCase("11", null)]
        [TestCase("9223372036854775807", null)]
        public void MaxAge_AtTheEndOfTheDateRange_IsExactWhileItFits(string maxAge, long? expectedSeconds)
        {
            var now = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc).AddTicks(-105 * TimeSpan.TicksPerSecond / 10);
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Max-Age=" + maxAge, now);

            var expires = jar.CreateSnapshot().Single().ExpiresAtUtc;

            Assert.IsTrue(expires.HasValue);
            Assert.AreEqual(DateTimeKind.Utc, expires.Value.Kind);
            Assert.AreEqual(
                expectedSeconds.HasValue ? now.AddTicks(expectedSeconds.Value * TimeSpan.TicksPerSecond) : DateTime.MaxValue,
                expires.Value);
        }

        // #1718: the range is checked before the addition. A runtime that converts an out-of-range double
        // to a small long throws nothing, so an exception must not decide whether the value fits.
        [Test]
        public void OverflowingMaxAge_SaturatesWithoutThrowing()
        {
            var jar = _clock.NewJar();
            int thread = Environment.CurrentManagedThreadId;
            var thrown = new List<string>();
            EventHandler<FirstChanceExceptionEventArgs> record = (_, e) =>
            {
                if (Environment.CurrentManagedThreadId == thread)
                    thrown.Add(e.Exception.GetType().Name);
            };

            AppDomain.CurrentDomain.FirstChanceException += record;
            try
            {
                try
                {
                    throw new InvalidOperationException("probe");
                }
                catch (InvalidOperationException)
                {
                }

                // A runtime that does not raise the event would make the assertion pass.
                if (thrown.Count == 0)
                    TestRequirements.IgnoreEnvironment("This runtime does not raise AppDomain.FirstChanceException.");
                thrown.Clear();

                Store(jar, "https://example.com/", "sid=1; Path=/; Max-Age=99999999999999999999999", T0);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= record;
            }

            Assert.IsEmpty(thrown);
            Assert.AreEqual(1, jar.Count);
        }

        [Test]
        public void NegativeOverflowingMaxAge_DeletesTheCookie()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/", T0);
            Store(jar, "https://example.com/", "sid=2; Path=/; Max-Age=-99999999999999999999999", T0);

            Assert.AreEqual(0, jar.Count);
        }

        [TestCase("0", true, 0L)]
        [TestCase("60", true, 60L)]
        [TestCase("-1", true, -1L)]
        [TestCase("007", true, 7L)]
        [TestCase("9223372036854775807", true, long.MaxValue)]
        [TestCase("9223372036854775808", true, long.MaxValue)]
        [TestCase("-9223372036854775808", true, long.MinValue)]
        [TestCase("-99999999999999999999", true, long.MinValue)]
        [TestCase("+5", false, 0L)]
        [TestCase("", false, 0L)]
        [TestCase("-", false, 0L)]
        [TestCase(" 5", false, 0L)]
        [TestCase("5-", false, 0L)]
        [TestCase("٥", false, 0L)]
        public void TryParseMaxAge_FollowsTheRfcGrammar(string value, bool expectedOk, long expectedSeconds)
        {
            bool ok = CookieJar.TryParseMaxAge(value, out var seconds);

            Assert.AreEqual(expectedOk, ok);
            Assert.AreEqual(expectedSeconds, seconds);
        }

        // ---- #766: last Path and last valid Expires win; Max-Age beats Expires ----

        [Test]
        public void LastPath_Wins()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/a; Path=/b", T0);

            Assert.AreEqual("sid=1", Header(jar, "https://example.com/b/x", T0));
            Assert.IsNull(Header(jar, "https://example.com/a/x", T0));
        }

        [Test]
        public void LastValidExpires_Wins_AndInvalidExpiresIsIgnored()
        {
            var jar = _clock.NewJar();
            Store(
                jar,
                "https://example.com/",
                "sid=1; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Expires=Fri, 01 Jan 2027 00:00:00 GMT; Expires=not-a-date",
                T0);

            Assert.AreEqual("sid=1", Header(jar, "https://example.com/", T0.AddDays(30)));
            Assert.IsNull(Header(jar, "https://example.com/", new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc)));
        }

        [Test]
        public void MaxAge_Wins_OverALaterExpires()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://example.com/", "sid=1; Path=/; Max-Age=60; Expires=Fri, 01 Jan 2027 00:00:00 GMT", T0);

            Assert.IsNull(Header(jar, "https://example.com/", T0.AddSeconds(61)));
        }

        private void Store(CookieJar jar, string uri, string setCookie, DateTime now)
        {
            _clock.UtcNow = now;
            jar.StoreFromSetCookieHeaders(new Uri(uri), new[] { setCookie });
        }

        private string Header(CookieJar jar, string uri, DateTime now)
        {
            _clock.UtcNow = now;
            return jar.GetCookieHeader(new Uri(uri), HttpMethod.GET, isCrossSiteRequest: false);
        }

        private sealed class RecordingHandler : IHttpHandler
        {
            public int ResponseStarts;
            public int Errors;

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                ResponseStarts++;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Errors++;
            }
        }
    }
}
