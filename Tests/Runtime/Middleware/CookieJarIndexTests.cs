using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #762, #769: a lookup reads only the cookies of the request host and its parent domains, a store
    /// scans the jar only when a cookie expired or a limit is exceeded, and no caller code runs under
    /// the jar's lock. The results stay those of a full scan.
    /// </summary>
    [TestFixture]
    public class CookieJarIndexTests
    {
        private const int Sites = 60;
        private const int CookiesPerSite = 50;

        private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // The clock of the jars below; Store and Header set it to the time of the call (#1457).
        private readonly CookieTestClock _clock = new CookieTestClock(T0);

        // ---- Record visits: 3000 cookies, 50 for each of 60 sites ----

        [TestCase("https://www.site7.example/", CookiesPerSite)]
        [TestCase("https://site7.example/", CookiesPerSite)]
        [TestCase("https://unknown.example/", 0)]
        [TestCase("https://notsite7.example/", 0)]
        public void Lookup_VisitsOnlyTheHostAndItsParentDomains(string uri, int expectedVisits)
        {
            var jar = FullJar();
            long before = jar.RecordVisits;

            var header = Header(jar, uri, T0.AddMinutes(1));

            Assert.AreEqual(expectedVisits, jar.RecordVisits - before);
            Assert.AreEqual(expectedVisits, header == null ? 0 : header.Split(';').Length);
        }

        [Test]
        public void Store_NothingExpiredNorOverALimit_VisitsNoStoredCookie()
        {
            var jar = FullJar();
            long before = jar.RecordVisits;

            Store(jar, "https://site7.example/", T0.AddMinutes(1), SiteCookies(7, 30, "new"));

            Assert.AreEqual(0, jar.RecordVisits - before);
            Assert.AreEqual(Sites * CookiesPerSite, jar.Count);
        }

        [Test]
        public void Store_FromAnInsecureOrigin_ChecksShadowingOnlyAgainstOverlappingDomains()
        {
            var jar = FullJar();
            long before = jar.RecordVisits;

            Store(jar, "http://site7.example/", T0.AddMinutes(1), SiteCookies(7, 30, "new"));

            Assert.AreEqual(30 * CookiesPerSite, jar.RecordVisits - before);
        }

        [Test]
        public void Store_OverTheTotalLimit_ScansOnceAndEvictsTheLeastRecentlyUsed()
        {
            var jar = FullJar();
            Header(jar, "https://site0.example/", T0.AddMinutes(1));
            long before = jar.RecordVisits;

            Store(jar, "https://extra.example/", T0.AddMinutes(2), "a=1; Path=/");

            Assert.AreEqual((Sites * CookiesPerSite) + 1, jar.RecordVisits - before);
            Assert.AreEqual(Sites * CookiesPerSite, jar.Count);
            Assert.AreEqual(1, jar.GetDomainCount("extra.example"));
            Assert.AreEqual(CookiesPerSite, jar.GetDomainCount("site0.example"));
        }

        [Test]
        public void ExpiredCookie_IsSweptByAnyCallOnceAndNotBefore()
        {
            var jar = _clock.NewJar();
            Store(jar, "https://a.example/", T0, "short=1; Path=/; Max-Age=60", "long=1; Path=/; Max-Age=600");
            Store(jar, "https://b.example/", T0, "session=1; Path=/");

            Assert.AreEqual("session=1", Header(jar, "https://b.example/", T0.AddSeconds(59)));
            Assert.AreEqual(3, jar.Count);

            // The lookup is for another host, and still sweeps the whole jar.
            Assert.AreEqual("session=1", Header(jar, "https://b.example/", T0.AddSeconds(60)));
            Assert.AreEqual(2, jar.Count);

            long before = jar.RecordVisits;
            Assert.IsNull(Header(jar, "https://c.example/", T0.AddSeconds(61)));
            Assert.AreEqual(0, jar.RecordVisits - before, "nothing can have expired since the sweep");

            Store(jar, "https://c.example/", T0.AddSeconds(600), "late=1; Path=/");
            Assert.AreEqual(0, jar.GetDomainCount("a.example"));
        }

        [Test]
        public void ReplacedCookie_FreesNoShareOfItsDomainLimit()
        {
            var jar = _clock.NewJar(maxCookiesPerDomain: 2, maxTotalCookies: 10);
            for (int i = 0; i < 5; i++)
                Store(jar, "https://a.example/", T0.AddMinutes(i), "a=" + i + "; Path=/", "b=" + i + "; Path=/");

            Store(jar, "https://www.a.example/", T0.AddMinutes(9), "c=1; Path=/; Domain=a.example");

            // Three cookies for two places: the oldest access, then the key, picks "a".
            Assert.AreEqual("b=4; c=1", Header(jar, "https://a.example/", T0.AddMinutes(10)));
        }

        // ---- Order of cookies that tie on every RFC 6265 section 5.4 rule ----

        [Test]
        public void SameNamePathAndTimeOnSeveralDomains_KeepTheOrderTheyWereStoredIn()
        {
            var parentFirst = _clock.NewJar();
            Store(parentFirst, "https://a.b.example/", T0, "sid=parent; Path=/; Domain=b.example", "sid=host; Path=/");
            Assert.AreEqual("sid=parent; sid=host", Header(parentFirst, "https://a.b.example/", T0));

            var hostFirst = _clock.NewJar();
            Store(hostFirst, "https://a.b.example/", T0, "sid=host; Path=/", "sid=parent; Path=/; Domain=b.example");
            Assert.AreEqual("sid=host; sid=parent", Header(hostFirst, "https://a.b.example/", T0));
        }

        // ---- No caller code under the lock ----

        [TestCase("sid=1; Path=/", TestName = "Store_HostOnlyCookie_PredicateRunsOutsideTheLock")]
        [TestCase("sid=1; Path=/; Domain=example.com", TestName = "Store_DomainCookie_PredicateRunsOutsideTheLock")]
        public void Store_PredicateRunsOutsideTheLock(string line)
        {
            CookieJar jar = null;
            int calls = 0;
            jar = _clock.NewJar(isPublicSuffix: domain =>
            {
                calls++;
                AssertLockIsFree(jar);
                return domain == "com";
            });

            Store(jar, "https://www.example.com/", T0, line);

            Assert.Greater(calls, 0);
            Assert.AreEqual(1, jar.Count);
        }

        [Test]
        public void Store_HeaderLinesAreReadOutsideTheLock()
        {
            var jar = _clock.NewJar();
            var lines = new CallbackList<string>(new[] { "a=1; Path=/", "b=2; Path=/" }, () => AssertLockIsFree(jar));

            Store(jar, "https://example.com/", T0, lines);

            Assert.AreEqual("a=1; b=2", Header(jar, "https://example.com/", T0));
        }

        [Test]
        public void RestoreSnapshot_EntriesAndPredicateRunOutsideTheLock()
        {
            var source = _clock.NewJar();
            Store(source, "https://www.example.com/", T0, "a=1; Path=/; Domain=example.com", "b=2; Path=/");

            CookieJar jar = null;
            int calls = 0;
            jar = _clock.NewJar(isPublicSuffix: domain =>
            {
                calls++;
                AssertLockIsFree(jar);
                return domain == "com";
            });

            jar.RestoreSnapshot(new CallbackList<CookieSnapshotEntry>(
                source.CreateSnapshot(includeSessionCookies: true), () => AssertLockIsFree(jar)));

            Assert.Greater(calls, 0);
            Assert.AreEqual(2, jar.Count);
        }

        // ---- The index agrees with a full scan after any sequence of changes ----

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void RandomChanges_LookupsAndCountsMatchAFullScanOfTheSnapshot(int seed)
        {
            string[] hosts = { "example.com", "a.example.com", "b.a.example.com", "xexample.com", "other.org", "a.other.org", "10.0.0.1" };
            string[] names = { "n0", "n1", "n2", "n|3" };
            string[] paths = { "/", "/x", "/x/y" };
            var random = new Random(seed);
            var now = T0;
            var jar = new CookieJar(5, 12, isPublicSuffix: d => false, useRegisteredPublicSuffixList: false, utcNow: () => now);
            IReadOnlyList<CookieSnapshotEntry> saved = Array.Empty<CookieSnapshotEntry>();
            int nonEmptyHeaders = 0;

            for (int step = 0; step < 1500; step++)
            {
                now = now.AddSeconds(random.Next(3));
                var host = hosts[random.Next(hosts.Length)];
                int action = random.Next(100);
                if (action == 0)
                    jar.Clear();
                else if (action < 4)
                    saved = jar.CreateSnapshot(includeSessionCookies: true);
                else if (action < 7)
                    jar.RestoreSnapshot(saved);
                else if (action < 20)
                    jar.Remove(names[random.Next(names.Length)], host, paths[random.Next(paths.Length)]);
                else
                    jar.StoreFromSetCookieHeaders(
                        new Uri((random.Next(3) == 0 ? "http://" : "https://") + host + "/"),
                        Enumerable.Range(0, 1 + random.Next(4)).Select(_ => RandomLine(random, host, names, paths)).ToList());

                foreach (var requestHost in hosts)
                {
                    var uri = new Uri("https://" + requestHost + "/x/y");
                    var expected = jar.CreateSnapshot(includeSessionCookies: true)
                        .Where(c => c.Domain == requestHost || (!c.HostOnly && requestHost.EndsWith("." + c.Domain, StringComparison.Ordinal)))
                        .OrderByDescending(c => c.Path.Length).ThenBy(c => c.CreatedAtUtc).ThenBy(c => c.Name, StringComparer.Ordinal)
                        .Select(c => c.Name + "=" + c.Value).ToList();

                    // Cookies that tie have unspecified order here, so compare as sets.
                    var header = jar.GetCookieHeader(uri, HttpMethod.GET, false);
                    CollectionAssert.AreEquivalent(expected, header == null ? Array.Empty<string>() : header.Split(new[] { "; " }, StringSplitOptions.None),
                        "seed " + seed + ", step " + step + ", host " + requestHost);
                    Assert.AreEqual(jar.CreateSnapshot(true).Count(c => c.Domain == requestHost), jar.GetDomainCount(requestHost));
                    nonEmptyHeaders += header == null ? 0 : 1;
                }

                Assert.LessOrEqual(jar.Count, 12);
                foreach (var group in jar.CreateSnapshot(true).GroupBy(c => CookieJar.GetLimitGroup(c.Domain, c.Domain == "10.0.0.1", null)))
                    Assert.LessOrEqual(group.Count(), 5, group.Key);
            }

            Assert.Greater(nonEmptyHeaders, 1000);
        }

        private static string RandomLine(Random random, string host, string[] names, string[] paths)
        {
            var line = names[random.Next(names.Length)] + "=" + random.Next(1000) + "; Path=" + paths[random.Next(paths.Length)];
            int dot = host.IndexOf('.');
            if (random.Next(2) == 0 && host != "10.0.0.1")
                line += "; Domain=" + (random.Next(2) == 0 || host.IndexOf('.', dot + 1) < 0 ? host : host.Substring(dot + 1));
            if (random.Next(3) == 0)
                line += "; Max-Age=" + random.Next(20);
            if (random.Next(4) == 0)
                line += "; Secure";
            return line;
        }

        private CookieJar FullJar()
        {
            var jar = _clock.NewJar();
            for (int site = 0; site < Sites; site++)
                Store(jar, "https://site" + site + ".example/", T0, SiteCookies(site, CookiesPerSite, "old"));

            Assert.AreEqual(Sites * CookiesPerSite, jar.Count);
            return jar;
        }

        private static List<string> SiteCookies(int site, int count, string value)
        {
            var lines = new List<string>(count);
            for (int i = 0; i < count; i++)
                lines.Add("c" + i + "=" + value + "; Path=/; Max-Age=86400; Domain=site" + site + ".example");
            return lines;
        }

        // Another thread can take the jar's lock while the calling thread is inside a store.
        private static void AssertLockIsFree(CookieJar jar)
        {
            Assert.IsTrue(Task.Run(() => jar.Count).Wait(TimeSpan.FromSeconds(10)), "caller code ran under the jar's lock");
        }

        private void Store(CookieJar jar, string uri, DateTime utcNow, params string[] lines)
        {
            Store(jar, uri, utcNow, (IReadOnlyList<string>)lines);
        }

        private void Store(CookieJar jar, string uri, DateTime utcNow, IReadOnlyList<string> lines)
        {
            _clock.UtcNow = utcNow;
            jar.StoreFromSetCookieHeaders(new Uri(uri), lines);
        }

        private string Header(CookieJar jar, string uri, DateTime utcNow)
        {
            _clock.UtcNow = utcNow;
            return jar.GetCookieHeader(new Uri(uri), HttpMethod.GET, isCrossSiteRequest: false);
        }

        private sealed class CallbackList<T> : IReadOnlyList<T>
        {
            private readonly IReadOnlyList<T> _items;
            private readonly Action _onRead;

            public CallbackList(IReadOnlyList<T> items, Action onRead)
            {
                _items = items;
                _onRead = onRead;
            }

            public int Count => _items.Count;

            public T this[int index]
            {
                get
                {
                    _onRead();
                    return _items[index];
                }
            }

            public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
