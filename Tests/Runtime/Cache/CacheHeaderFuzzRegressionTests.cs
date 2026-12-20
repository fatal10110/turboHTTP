using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// Fixed-seed mutation tests for the cache's freshness inputs: Cache-Control (RFC 9111 Section 5.2), Age
    /// (5.1), Expires and Date (5.3), the expiry arithmetic over them (4.2.1, 4.2.3) and Vary (4.1). The Unity mirror of
    /// the <c>cache-headers</c> target in Tools~/fuzz/Targets.cs (#901). The parsers are total: any exception,
    /// or a delta outside 0..2^31 seconds, is a defect.
    /// </summary>
    [TestFixture]
    public class CacheHeaderFuzzRegressionTests
    {
        private const int Iterations = 2000;
        private const int MaxLength = 1024;

        private static readonly DateTime Now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan MaxDelta = TimeSpan.FromSeconds(2147483648d);

        // Header field lines separated by LF, as in Tools~/fuzz/Seeds.cs.
        private static readonly byte[][] Seeds =
        {
            SeededMutator.Ascii("Cache-Control: max-age=60\nDate: Thu, 01 Jan 2026 00:00:00 GMT"),
            SeededMutator.Ascii("Cache-Control: no-cache=\"set-cookie, max-age=600\", max-age=5"),
            SeededMutator.Ascii("Cache-Control: max-age=99999999999999999999, stale-while-revalidate=2147483649\nAge: 99999999999999999999"),
            SeededMutator.Ascii("Cache-Control: max-age=60, max-age=0\nCache-Control: no-store"),
            SeededMutator.Ascii("Cache-Control: max-age=abc, max-age=10\nExpires: Thu, 01 Jan 2026 01:00:00 GMT"),
            SeededMutator.Ascii("Expires: Thu, 01 Jan 2026 01:00:00 GMT\nDate: Thu, 01 Jan 2026 00:00:00 GMT\nAge: 600"),
            SeededMutator.Ascii("Expires: Sunday, 06-Nov-94 08:49:37 GMT\nDate: Sun Nov  6 08:49:37 1994"),
            SeededMutator.Ascii("Expires: Fri, 31 Dec 9999 23:59:59 GMT\nDate: Mon, 01 Jan 0001 00:00:00 GMT"),
            SeededMutator.Ascii("Cache-Control: min-fresh=10, only-if-cached, s-maxage=5, must-revalidate, public, no-cache"),
            SeededMutator.Ascii("Vary: Accept-Encoding, accept-language\nVary: X-Api-Key, accept-encoding\nX-Api-Key: secret-api-key-value-1234"),
            SeededMutator.Ascii("Vary: Accept, *\nCache-Control: max-age=60"),
        };

        [Test]
        public void CacheHeaders_MutatedFields_ParseWithoutThrowingAndStayBounded()
        {
            AssertAsync.Run(() => SeededMutator.RunAsync("cache-headers", 901, Iterations, MaxLength, Seeds, data =>
            {
                var headers = new HttpHeaders();
                foreach (var line in SeededMutator.Lines(data, 0))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0)
                        continue;
                    try
                    {
                        headers.Add(line.Substring(0, colon).Trim(), line.Substring(colon + 1).Trim());
                    }
                    catch (ArgumentException)
                    {
                        // Not a field the header reader would have produced.
                        continue;
                    }
                }

                var directives = CacheInterceptor.ParseCacheControl(headers.GetValues("Cache-Control"));
                AssertDelta(directives.MaxAge);
                AssertDelta(directives.StaleWhileRevalidate);
                AssertDelta(directives.MinFresh);
                Assert.IsFalse(directives.MaxAgeInvalid && directives.MaxAge.HasValue, "max-age both invalid and set");
                Assert.GreaterOrEqual(CacheInterceptor.ParseAgeSeconds(headers), 0);

                CacheInterceptor.ResolveExpiry(Now, directives, headers);
                CacheInterceptor.ResolveExpiry(DateTime.MaxValue.AddDays(-1), directives, headers);
                CacheInterceptor.ResolveExpiry(DateTime.MinValue.AddDays(1), directives, headers);
                if (CacheInterceptor.TryParseHttpDate(headers.Get("Expires"), out var expires))
                    Assert.AreEqual(DateTimeKind.Utc, expires.Kind);

                if (CacheInterceptor.TryResolveVary(headers, out var names, out bool wildcard) && !wildcard)
                {
                    Assert.LessOrEqual(names.Length, 32);
                    CollectionAssert.AreEqual(names, CacheInterceptor.ParseSignature(CacheInterceptor.BuildSignature(names)));
                    var key = CacheInterceptor.BuildVaryKey(headers, names);
                    if (names.Length > 0)
                        StringAssert.EndsWith(";", key);
                }

                return Task.CompletedTask;
            }));
        }

        private static void AssertDelta(TimeSpan? delta)
        {
            if (delta.HasValue)
                Assert.IsTrue(delta.Value >= TimeSpan.Zero && delta.Value <= MaxDelta, "delta-seconds out of range: " + delta.Value);
        }
    }
}
