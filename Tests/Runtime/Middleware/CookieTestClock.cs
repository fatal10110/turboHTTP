using System;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// A settable clock for <see cref="CookieJar"/> tests (#1457): the jars it creates read
    /// <see cref="UtcNow"/> through the jar's internal clock seam.
    /// </summary>
    internal sealed class CookieTestClock
    {
        public CookieTestClock(DateTime utcNow)
        {
            UtcNow = utcNow;
        }

        public DateTime UtcNow { get; set; }

        /// <summary>A jar with the limits and the public-suffix rules of the public constructor, on this clock.</summary>
        public CookieJar NewJar(int maxCookiesPerDomain = 50, int maxTotalCookies = 3000, Func<string, bool> isPublicSuffix = null)
        {
            return new CookieJar(
                maxCookiesPerDomain, maxTotalCookies, isPublicSuffix, useRegisteredPublicSuffixList: true, utcNow: () => UtcNow);
        }
    }
}
