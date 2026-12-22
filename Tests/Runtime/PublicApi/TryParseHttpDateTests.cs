using System;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary><see cref="HttpHeaders.TryParseHttpDate"/>: the formats of RFC 9110 Section 5.6.7 (#76).</summary>
    [TestFixture]
    public class TryParseHttpDateTests
    {
        [TestCase("Sun, 06 Nov 1994 08:49:37 GMT")]
        [TestCase("Sunday, 06-Nov-94 08:49:37 GMT")]
        [TestCase("Sun Nov  6 08:49:37 1994")]
        [TestCase(" \tSun, 06 Nov 1994 08:49:37 GMT ")]
        public void TheThreeFormats_AreRead(string value)
        {
            Assert.IsTrue(HttpHeaders.TryParseHttpDate(value, out var date));
            Assert.AreEqual(new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero), date);
            Assert.AreEqual(TimeSpan.Zero, date.Offset);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("120")]
        [TestCase("1994-11-06T08:49:37Z")]
        [TestCase("Sun, 06 Nov 1994 08:49:37 +0000")]
        [TestCase("Sun, 31 Feb 1994 08:49:37 GMT")]
        public void AnythingElse_IsRejected(string value)
        {
            Assert.IsFalse(HttpHeaders.TryParseHttpDate(value, out var date));
            Assert.AreEqual(default(DateTimeOffset), date);
        }
    }
}
