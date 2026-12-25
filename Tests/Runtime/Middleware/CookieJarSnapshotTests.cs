using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #759: an application ends a session (Clear, Remove) and persists cookies
    /// (CreateSnapshot, RestoreSnapshot) without rebuilding the client, and a snapshot cannot plant a
    /// cookie no Set-Cookie header could have stored (RFC 6265 section 5.3).
    /// </summary>
    [TestFixture]
    public class CookieJarSnapshotTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        // ---- Round trip ----

        [Test]
        public void PersistentCookie_RoundTripsIntoANewJar_AndKeepsItsExpiry()
        {
            var jar = Jar(T0);
            Store(jar, "https://www.example.com/", "sid=abc; Path=/app; Domain=example.com; Max-Age=60; Secure; HttpOnly; SameSite=Strict");

            var entry = jar.CreateSnapshot().Single();
            Assert.AreEqual("sid", entry.Name);
            Assert.AreEqual("abc", entry.Value);
            Assert.AreEqual("example.com", entry.Domain);
            Assert.IsFalse(entry.HostOnly);
            Assert.AreEqual("/app", entry.Path);
            Assert.AreEqual(T0.AddSeconds(60), entry.ExpiresAtUtc);
            Assert.IsTrue(entry.Secure);
            Assert.IsTrue(entry.HttpOnly);
            Assert.AreEqual(CookieSameSite.Strict, entry.SameSite);
            Assert.AreEqual(T0, entry.CreatedAtUtc);

            var clock = new CookieTestClock(T0.AddSeconds(30));
            var restored = clock.NewJar();
            restored.RestoreSnapshot(new[] { entry });

            clock.UtcNow = T0.AddSeconds(59);
            Assert.AreEqual("sid=abc", Header(restored, "https://api.example.com/app/x"));
            Assert.IsNull(Header(restored, "http://api.example.com/app/x"));
            Assert.IsNull(restored.GetCookieHeader(new Uri("https://api.example.com/app/x"), HttpMethod.GET, true));
            clock.UtcNow = T0.AddSeconds(60);
            Assert.IsNull(Header(restored, "https://api.example.com/app/x"));
        }

        [TestCase("https://example.com/a/b", "sid=1")]
        [TestCase("https://example.com/", "sid=\"a b\"; Path=/a?b#c")]
        [TestCase("https://example.com/", "sid=a=b\tc; Path=/")]
        [TestCase("https://example.com/", "sid=; Path=/; SameSite=None; Secure")]
        [TestCase("https://example.com/", "__Host-sid=1; Path=/; Secure; SameSite=Lax")]
        [TestCase("https://example.com/", "__Secure-sid=1; Path=/; Secure; Domain=.EXAMPLE.com")]
        [TestCase("https://example.com/v;1/50%25%20x/page", "sid=1")]
        [TestCase("https://b\u00fccher.example/", "sid=1; Path=/; Domain=xn--bcher-kva.example")]
        [TestCase("https://co.uk/", "sid=1; Path=/; Domain=co.uk")]
        [TestCase("http://localhost:8080/", "sid=1; Path=/")]
        [TestCase("http://192.0.2.7/", "sid=1; Path=/; Domain=192.0.2.7")]
        [TestCase("http://[2001:db8::1]/", "sid=1; Path=/")]
        public void EveryCookieAServerCanStore_RoundTripsUnchanged(string requestUri, string setCookie)
        {
            var jar = Jar(T0);
            Store(jar, requestUri, setCookie);
            var snapshot = jar.CreateSnapshot(includeSessionCookies: true);
            Assert.AreEqual(1, snapshot.Count);

            var restored = Jar(T0.AddDays(1));
            restored.RestoreSnapshot(snapshot);

            AssertSameEntry(snapshot[0], restored.CreateSnapshot(includeSessionCookies: true).Single());
        }

        [Test]
        public void DefaultPathLongerThanAPathAttribute_RoundTrips()
        {
            var longPath = "/" + new string('p', CookieJar.MaxAttributeValueLength + 1);
            var jar = Jar(T0);
            Store(jar, "https://example.com" + longPath + "/page", "sid=1");

            var restored = Jar(T0);
            restored.RestoreSnapshot(jar.CreateSnapshot(includeSessionCookies: true));

            Assert.AreEqual(longPath, restored.CreateSnapshot(includeSessionCookies: true).Single().Path);
        }

        [Test]
        public void HeaderOrder_FollowsTheOriginalCreationTime()
        {
            var clock = new CookieTestClock(T0);
            var jar = clock.NewJar();
            Store(jar, "https://example.com/", "z=1; Path=/; Max-Age=600");
            clock.UtcNow = T0.AddSeconds(1);
            Store(jar, "https://example.com/", "a=1; Path=/; Max-Age=600");

            var restored = Jar(T0.AddSeconds(5));
            restored.RestoreSnapshot(jar.CreateSnapshot().Reverse().ToArray());

            Assert.AreEqual("z=1; a=1", Header(restored, "https://example.com/"));
        }

        [Test]
        public void SecureCookieAndNonSecureCookieBelowIt_RoundTripTogether()
        {
            var jar = Jar(T0);
            Store(jar, "https://example.com/", "sid=root; Path=/; Secure", "sid=deep; Path=/a");

            var restored = Jar(T0);
            restored.RestoreSnapshot(jar.CreateSnapshot(includeSessionCookies: true));

            Assert.AreEqual("sid=deep; sid=root", Header(restored, "https://example.com/a"));
        }

        // ---- Expiry and session cookies ----

        [Test]
        public void ExpiredCookies_AreNeitherExportedNorRestored()
        {
            var jar = Jar(T0);
            Store(jar, "https://example.com/", "short=1; Path=/; Max-Age=10", "long=1; Path=/; Max-Age=100");
            var snapshot = jar.CreateSnapshot();
            Assert.AreEqual(2, snapshot.Count);

            var later = Jar(T0.AddSeconds(10));
            later.RestoreSnapshot(snapshot);
            Assert.AreEqual("long", later.CreateSnapshot(includeSessionCookies: true).Single().Name);

            // Still in the jar (nothing swept it), but expired by the jar's clock.
            var now = T0;
            var aging = new CookieJar(50, 3000, null, true, () => now);
            Store(aging, "https://example.com/", "short=1; Path=/; Max-Age=10");
            now = T0.AddSeconds(10);
            Assert.AreEqual(1, aging.Count);
            Assert.IsEmpty(aging.CreateSnapshot(includeSessionCookies: true));
        }

        [Test]
        public void ExpiredEntry_DoesNotDeleteTheStoredCookie()
        {
            var jar = Jar(T0);
            Store(jar, "https://example.com/", "sid=live; Path=/");

            jar.RestoreSnapshot(new[] { Entry(value: "old", expiresAtUtc: T0) });

            Assert.AreEqual("sid=live", Header(jar, "https://example.com/"));
        }

        [Test]
        public void SessionCookies_AreExportedOnlyOnRequest()
        {
            var jar = Jar(T0);
            Store(jar, "https://example.com/", "session=1; Path=/", "remember=1; Path=/; Max-Age=60");

            Assert.AreEqual("remember", jar.CreateSnapshot().Single().Name);
            Assert.AreEqual(2, jar.CreateSnapshot(includeSessionCookies: true).Count);
        }

        [Test]
        public void EntryTimes_AreReadAsUtc()
        {
            var unspecified = DateTime.SpecifyKind(T0, DateTimeKind.Unspecified);
            var entry = Entry(expiresAtUtc: unspecified, createdAtUtc: T0.ToLocalTime());

            Assert.AreEqual(DateTimeKind.Utc, entry.ExpiresAtUtc.Value.Kind);
            Assert.AreEqual(T0, entry.ExpiresAtUtc.Value);
            Assert.AreEqual(DateTimeKind.Utc, entry.CreatedAtUtc.Kind);
            Assert.AreEqual(T0, entry.CreatedAtUtc);
        }

        [Test]
        public void FutureCreationTime_BecomesTheRestoreTime()
        {
            var jar = Jar(T0);
            jar.RestoreSnapshot(new[] { Entry(createdAtUtc: T0.AddYears(5)) });

            Assert.AreEqual(T0, jar.CreateSnapshot(includeSessionCookies: true).Single().CreatedAtUtc);
        }

        // ---- A hostile or old snapshot ----

        [Test]
        public void EntryNoServerCouldHaveSet_IsSkipped_AndTheRestIsRestored()
        {
            var hostile = new Dictionary<string, CookieSnapshotEntry>
            {
                ["default entry"] = default,
                ["null name"] = Entry(name: null),
                ["empty name"] = Entry(name: ""),
                ["name with ="] = Entry(name: "a=b"),
                ["name with ;"] = Entry(name: "a;b"),
                ["name with padding"] = Entry(name: " a"),
                ["name with CRLF"] = Entry(name: "a\r\nX"),
                ["name outside Latin-1"] = Entry(name: "a\u0100"),
                ["null value"] = Entry(value: null),
                ["value with CRLF"] = Entry(value: "1\r\nX-Evil: 1"),
                ["value with ;"] = Entry(value: "1; admin=1"),
                ["value with attribute"] = Entry(value: "1; Path=/x"),
                ["value with padding"] = Entry(value: "1 "),
                ["value outside Latin-1"] = Entry(value: "\u0100"),
                ["oversized value"] = Entry(value: new string('v', CookieJar.MaxNameValueLength)),
                ["null domain"] = Entry(domain: null),
                ["empty domain"] = Entry(domain: ""),
                ["domain with path"] = Entry(domain: "example.com/x"),
                ["domain with port"] = Entry(domain: "example.com:8443"),
                ["domain with user"] = Entry(domain: "user@example.com"),
                ["domain with attribute"] = Entry(domain: "example.com; Secure", hostOnly: false),
                ["domain with empty label"] = Entry(domain: "example..com", hostOnly: false),
                ["domain with trailing dot"] = Entry(domain: "com.", hostOnly: false),
                ["single-label suffix"] = Entry(domain: "com", hostOnly: false),
                ["multi-label suffix"] = Entry(domain: "co.uk", hostOnly: false),
                ["IPv4 domain cookie"] = Entry(domain: "192.0.2.7", hostOnly: false),
                ["IPv6 domain cookie"] = Entry(domain: "[2001:db8::1]", hostOnly: false),
                ["null path"] = Entry(path: null),
                ["empty path"] = Entry(path: ""),
                ["relative path"] = Entry(path: "x"),
                ["path with attribute"] = Entry(path: "/; Domain=com"),
                ["URI path with lone surrogate"] = Entry(path: "/" + new string((char)0xD800, 1) + ";x"),
                ["path with CRLF"] = Entry(path: "/\r\nx"),
                ["oversized path with query"] = Entry(path: "/" + new string('p', CookieJar.MaxAttributeValueLength) + "?q"),
                ["__Secure- without Secure"] = Entry(name: "__Secure-sid"),
                ["__Host- without Secure"] = Entry(name: "__Host-sid"),
                ["__Host- with Domain"] = Entry(name: "__Host-sid", hostOnly: false, secure: true),
                ["__Host- below the root"] = Entry(name: "__host-sid", path: "/x", secure: true),
                ["undefined SameSite"] = Entry(sameSite: (CookieSameSite)99),
            };

            foreach (var pair in hostile)
            {
                var jar = Jar(T0);
                jar.RestoreSnapshot(new[] { pair.Value, Entry(name: "good") });

                var stored = jar.CreateSnapshot(includeSessionCookies: true).Select(entry => entry.Name);
                CollectionAssert.AreEqual(new[] { "good" }, stored, pair.Key);
            }
        }

        // Mono throws IndexOutOfRangeException from Uri.IdnHost for these names. Whether the bad entry
        // itself is stored is not asserted: .NET accepts the names as hosts.
        [TestCase("xn--1.com")]
        [TestCase("xn--zz.example")]
        [TestCase("xn--99999999.com")]
        public void MalformedPunycodeHost_DoesNotThrow_AndTheRestIsRestored(string host)
        {
            var jar = Jar(T0);

            Assert.DoesNotThrow(() => jar.RestoreSnapshot(new[]
            {
                Entry(name: "before"),
                Entry(name: "bad", domain: host),
                Entry(name: "bad", domain: host, hostOnly: false),
                Entry(name: "after")
            }));

            var header = Header(jar, "https://example.com/");
            StringAssert.Contains("before=1", header);
            StringAssert.Contains("after=1", header);

            Assert.DoesNotThrow(() => Store(jar, "https://" + host + "/", "sid=1; Path=/"));
            Assert.DoesNotThrow(() => Header(jar, "https://" + host + "/"));
        }

        [Test]
        public void DomainCookieOnASuffixTheListLearnedLater_IsSkipped()
        {
            var old = new CookieJar(50, 3000, _ => false, true, () => T0);
            Store(old, "https://a.tenant.example/", "sid=1; Path=/; Domain=tenant.example; Max-Age=60");
            var snapshot = old.CreateSnapshot();
            Assert.AreEqual(1, snapshot.Count);

            var current = new CookieJar(50, 3000, domain => domain == "tenant.example", true, () => T0);
            current.RestoreSnapshot(snapshot);

            Assert.AreEqual(0, current.Count);
        }

        [Test]
        public void NonSecureEntry_CannotShadowAStoredSecureCookie()
        {
            var jar = Jar(T0);
            Store(jar, "https://example.com/", "sid=real; Path=/; Secure");

            jar.RestoreSnapshot(new[] { Entry(value: "planted"), Entry(value: "planted", path: "/a") });
            Assert.AreEqual("sid=real", Header(jar, "https://example.com/a"));

            jar.RestoreSnapshot(new[] { Entry(value: "newer", secure: true) });
            Assert.AreEqual("sid=newer", Header(jar, "https://example.com/a"));
        }

        [Test]
        public void Limits_ApplyToRestoredCookies()
        {
            var jar = new CookieJar(2, 3, null, true, () => T0);
            var snapshot = new List<CookieSnapshotEntry>();
            for (int i = 0; i < 10; i++)
            {
                snapshot.Add(Entry(name: "a" + i, domain: "h" + i + ".example.com"));
                snapshot.Add(Entry(name: "b" + i, domain: "h" + i + ".example.org"));
            }

            jar.RestoreSnapshot(snapshot);

            var domains = jar.CreateSnapshot(includeSessionCookies: true).Select(entry => entry.Domain).ToArray();
            Assert.AreEqual(3, domains.Length);
            Assert.LessOrEqual(domains.Count(domain => domain.EndsWith(".example.com", StringComparison.Ordinal)), 2);
            Assert.LessOrEqual(domains.Count(domain => domain.EndsWith(".example.org", StringComparison.Ordinal)), 2);
        }

        // ---- Merge, redaction, lifecycle ----

        [Test]
        public void Restore_MergesAndReplacesTheSameCookie()
        {
            var jar = Jar(T0);
            Store(jar, "https://example.com/", "sid=current; Path=/", "other=1; Path=/");

            jar.RestoreSnapshot(new[] { Entry(value: "restored") });

            Assert.AreEqual(2, jar.Count);
            StringAssert.Contains("sid=restored", Header(jar, "https://example.com/"));
        }

        [Test]
        public void ToString_NeverShowsTheValue()
        {
            var entry = Entry(value: "s3cret");

            Assert.AreEqual("sid=[REDACTED]; Domain=example.com; Path=/", entry.ToString());
            StringAssert.DoesNotContain("s3cret", $"{entry}");
            Assert.DoesNotThrow(() => default(CookieSnapshotEntry).ToString());
        }

        [Test]
        public void InvalidCalls_Throw()
        {
            var jar = Jar(T0);
            Assert.Throws<ArgumentNullException>(() => jar.RestoreSnapshot(null));

            jar.Dispose();
            Assert.Throws<ObjectDisposedException>(() => jar.CreateSnapshot());
            Assert.Throws<ObjectDisposedException>(() => jar.RestoreSnapshot(Array.Empty<CookieSnapshotEntry>()));
        }

        [Test]
        public void Logout_ThroughTheInterceptorJar_EndsTheSessionWithoutRebuildingTheClient()
        {
            AssertAsync.Run(async () =>
            {
                var sentCookies = new List<string>();
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    sentCookies.Add(req.Headers.Get("Cookie"));
                    var headers = new HttpHeaders();
                    if (req.Uri.AbsolutePath == "/login")
                    {
                        headers.Add("Set-Cookie", "session=1; Path=/");
                        headers.Add("Set-Cookie", "theme=dark; Path=/");
                    }

                    return Task.FromResult(new UHttpResponse(HttpStatusCode.OK, headers, Array.Empty<byte>(), ctx.Elapsed, req));
                });

                var interceptor = new CookieInterceptor();
                var pipeline = new TestInterceptorPipeline(new[] { interceptor }, transport);

                await SendAsync(pipeline, "https://example.test/login");
                Assert.IsTrue(interceptor.Jar.Remove("session", "example.test"));
                await SendAsync(pipeline, "https://example.test/home");
                interceptor.Jar.Clear();
                await SendAsync(pipeline, "https://example.test/home");

                CollectionAssert.AreEqual(new[] { null, "theme=dark", null }, sentCookies);
            });
        }

        private static async Task SendAsync(TestInterceptorPipeline pipeline, string uri)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri(uri));
            await pipeline.ExecuteAsync(request, new RequestContext(request));
        }

        private static CookieJar Jar(DateTime now)
        {
            return new CookieJar(50, 3000, isPublicSuffix: null, useRegisteredPublicSuffixList: true, utcNow: () => now);
        }

        private static CookieSnapshotEntry Entry(
            string name = "sid",
            string value = "1",
            string domain = "example.com",
            bool hostOnly = true,
            string path = "/",
            DateTime? expiresAtUtc = null,
            bool secure = false,
            CookieSameSite sameSite = CookieSameSite.Unspecified,
            DateTime? createdAtUtc = null)
        {
            return new CookieSnapshotEntry(
                name, value, domain, hostOnly, path, expiresAtUtc, secure, httpOnly: false, sameSite, createdAtUtc ?? T0);
        }

        private static void AssertSameEntry(CookieSnapshotEntry expected, CookieSnapshotEntry actual)
        {
            Assert.AreEqual(expected.Name, actual.Name);
            Assert.AreEqual(expected.Value, actual.Value);
            Assert.AreEqual(expected.Domain, actual.Domain);
            Assert.AreEqual(expected.HostOnly, actual.HostOnly);
            Assert.AreEqual(expected.Path, actual.Path);
            Assert.AreEqual(expected.ExpiresAtUtc, actual.ExpiresAtUtc);
            Assert.AreEqual(expected.Secure, actual.Secure);
            Assert.AreEqual(expected.HttpOnly, actual.HttpOnly);
            Assert.AreEqual(expected.SameSite, actual.SameSite);
            Assert.AreEqual(expected.CreatedAtUtc, actual.CreatedAtUtc);
        }

        private static void Store(CookieJar jar, string uri, params string[] setCookies)
        {
            jar.StoreFromSetCookieHeaders(new Uri(uri), setCookies);
        }

        private static string Header(CookieJar jar, string uri)
        {
            return jar.GetCookieHeader(new Uri(uri), HttpMethod.GET, isCrossSiteRequest: false);
        }
    }
}
