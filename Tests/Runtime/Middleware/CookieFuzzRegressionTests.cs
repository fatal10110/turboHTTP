using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Fixed-seed mutation tests for Set-Cookie parsing and storage and the Cookie header the jar builds
    /// (RFC 6265 Sections 5.2-5.4), the Unity mirror of the <c>set-cookie</c> target in
    /// Tools~/fuzz/Targets.cs (#901). The jar ignores a malformed field, so no exception may escape; a
    /// Cookie header with CR, LF or NUL, or a cookie sent to a host no origin can set cookies for, is a defect.
    /// </summary>
    [TestFixture]
    public class CookieFuzzRegressionTests
    {
        private const int Iterations = 2000;
        private const int MaxLength = 1024;

        private static readonly Uri[] Origins =
        {
            new Uri("https://www.example.com/a/b/c"),
            new Uri("http://example.com/"),
            new Uri("https://sub.www.example.com/a"),
            new Uri("http://192.0.2.1/x/"),
            new Uri("http://localhost:8080/"),
        };

        private static readonly DateTime Now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // [origin selector][Set-Cookie values separated by LF], as in Tools~/fuzz/Seeds.cs.
        private static readonly byte[][] Seeds =
        {
            SeededMutator.Ascii("\0sid=1; Path=/"),
            SeededMutator.Ascii("\0a=1; Path=/\nb=2; Path=/\na=; Path=/; Max-Age=0\na=4; Path=/"),
            SeededMutator.Ascii("\0sid=1; Path=/; Domain=other.test; Domain=example.com"),
            SeededMutator.Ascii("\0id=a3fWa; Expires=Wed, 21 Oct 2015 07:28:00 GMT; Secure; HttpOnly\nid2=b; Expires=Thu, 01 Jan 2099 00:00:00 GMT"),
            SeededMutator.Ascii("\0lang=en-US; Max-Age=3600; SameSite=Lax; Path=/a\nx=1; SameSite=Strict; Path=/a/b/\ny=2; SameSite=None; Secure"),
            SeededMutator.Ascii("\0__Host-x=1; Secure; Path=/\n__Secure-y=2; Secure; Domain=example.com"),
            SeededMutator.Ascii("\0m1=1; Max-Age=+5\nm2=1; Max-Age=-1\nm3=1; Max-Age=99999999999999999999"),
            SeededMutator.Ascii("\u0002d=1; Domain=example.com; Path=/\ne=2; Domain=www.example.com\nf=3; Domain=com"),
            SeededMutator.Ascii("\u0003ip=1; Domain=192.0.2.1\nip2=2; Domain=0.2.1; Path=/x"),
        };

        [Test]
        public void SetCookie_MutatedFields_NeverThrowOrLeakAcrossHosts()
        {
            AssertAsync.Run(() => SeededMutator.RunAsync("set-cookie", 901, Iterations, MaxLength, Seeds, data =>
            {
                if (data.Length == 0)
                    return Task.CompletedTask;

                var origin = Origins[data[0] % Origins.Length];
                var clock = new CookieTestClock(Now);
                using (var jar = clock.NewJar(maxCookiesPerDomain: 16, maxTotalCookies: 64))
                {
                    jar.StoreFromSetCookieHeaders(origin, SeededMutator.Lines(data, 1));

                    AssertClean(jar.GetCookieHeader(origin, HttpMethod.GET, isCrossSiteRequest: false));
                    AssertClean(jar.GetCookieHeader(new Uri(origin, "/"), HttpMethod.POST, isCrossSiteRequest: true));
                    AssertClean(jar.GetCookieHeader(new Uri("http://www.example.com/a/b/c/d"), HttpMethod.GET, isCrossSiteRequest: false));
                    clock.UtcNow = Now.AddYears(1);
                    AssertClean(jar.GetCookieHeader(origin, HttpMethod.GET, isCrossSiteRequest: false));

                    // No origin domain-matches other.test (RFC 6265 Section 5.3 step 6).
                    clock.UtcNow = Now;
                    var foreign = jar.GetCookieHeader(new Uri("https://other.test/"), HttpMethod.GET, isCrossSiteRequest: false);
                    Assert.IsTrue(string.IsNullOrEmpty(foreign), "a cookie reached other.test");
                }

                return Task.CompletedTask;
            }));
        }

        private static void AssertClean(string header)
        {
            if (header == null)
                return;
            Assert.AreEqual(-1, header.IndexOfAny(new[] { '\r', '\n', '\0' }), "control character in the Cookie header");
        }
    }
}
