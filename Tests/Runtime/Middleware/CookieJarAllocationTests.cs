#if NETCOREAPP
using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #762, #769: exact managed allocations of the cookie jar on .NET. A lookup that finds nothing
    /// allocates nothing, and what a response costs does not depend on how full the jar is.
    /// </summary>
    [TestFixture]
    public sealed class CookieJarAllocationTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [Test]
        public void Lookup_EmptyJar_AllocatesNothing()
        {
            Assert.AreEqual(0, LookupBytes(new CookieJar(), "https://www.example.com/path"));
        }

        [Test]
        public void Lookup_NoCookieForTheHost_AllocatesNothing()
        {
            Assert.AreEqual(0, LookupBytes(FilledJar(60), "https://www.example.com/path"));
        }

        [Test]
        public void Store_ThirtyCookieResponse_CostsTheSameOnAFullJar()
        {
            long small = StoreBytes(FilledJar(1));
            long full = StoreBytes(FilledJar(60));
            TestContext.WriteLine("30-cookie response: " + small + " bytes on 50 cookies, " + full + " bytes on 3000");

            Assert.AreEqual(small, full);
        }

        private static long LookupBytes(CookieJar jar, string url)
        {
            var uri = new Uri(url);
            long bytes = ThreadAllocations.PerRun(() => jar.GetCookieHeader(uri, HttpMethod.GET, isCrossSiteRequest: false));
            Assert.IsNull(jar.GetCookieHeader(uri, HttpMethod.GET, isCrossSiteRequest: false));
            return bytes;
        }

        private static long StoreBytes(CookieJar jar)
        {
            var uri = new Uri("https://site0.example/");
            var lines = SiteCookies(0, 30);
            int count = jar.Count;
            long bytes = ThreadAllocations.PerRun(() => jar.StoreFromSetCookieHeaders(uri, lines, T0));
            Assert.AreEqual(count, jar.Count);
            return bytes;
        }

        private static CookieJar FilledJar(int sites)
        {
            var jar = new CookieJar(50, 3000, isPublicSuffix: null, useRegisteredPublicSuffixList: false, utcNow: () => T0);
            for (int site = 0; site < sites; site++)
                jar.StoreFromSetCookieHeaders(new Uri("https://site" + site + ".example/"), SiteCookies(site, 50));

            Assert.AreEqual(sites * 50, jar.Count);
            return jar;
        }

        private static List<string> SiteCookies(int site, int count)
        {
            var lines = new List<string>(count);
            for (int i = 0; i < count; i++)
                lines.Add("c" + i + "=value; Path=/; Max-Age=86400; Domain=site" + site + ".example");
            return lines;
        }
    }
}
#endif
