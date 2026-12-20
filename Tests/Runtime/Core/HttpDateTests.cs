using System;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The shared HTTP-date parser accepts the three RFC 9110 Section 5.6.7 formats and nothing else (#460).
    /// </summary>
    public class HttpDateTests
    {
        private const int ReferenceYear = 2026;

        private static readonly DateTimeOffset Expected = new DateTimeOffset(1994, 11, 6, 8, 49, 37, TimeSpan.Zero);

        [TestCase("Sun, 06 Nov 1994 08:49:37 GMT")]
        [TestCase("Sunday, 06-Nov-94 08:49:37 GMT")]
        [TestCase("Sun Nov  6 08:49:37 1994")]
        [TestCase(" \tSun, 06 Nov 1994 08:49:37 GMT\t ")]
        public void TryParse_AcceptsTheThreeHttpDateFormats(string value)
        {
            Assert.IsTrue(HttpDate.TryParse(value, ReferenceYear, out var parsed), value);
            Assert.AreEqual(Expected, parsed);
            Assert.AreEqual(TimeSpan.Zero, parsed.Offset);
        }

        [Test]
        public void TryParse_AsctimeTwoDigitDay_IsAccepted()
        {
            Assert.IsTrue(HttpDate.TryParse("Thu Nov 16 08:49:37 1994", ReferenceYear, out var parsed));
            Assert.AreEqual(new DateTimeOffset(1994, 11, 16, 8, 49, 37, TimeSpan.Zero), parsed);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        [TestCase("2030-01-01")]
        [TestCase("01/02/2030")]
        [TestCase("2030-01-01T00:00:00Z")]
        [TestCase("Tue, 01 Jan 2030 00:00:00 UTC")]
        [TestCase("Tue, 01 Jan 2030 00:00:00 gmt")]
        [TestCase("tue, 01 Jan 2030 00:00:00 GMT")]
        [TestCase("Tue, 01 jan 2030 00:00:00 GMT")]
        [TestCase("Tue, 01 Jan 2030 00:00:00 +0000")]
        [TestCase("Tue, 1 Jan 2030 00:00:00 GMT")]
        [TestCase("Tue, 01 Jan 2030 00:00:00 GMT extra")]
        [TestCase("Tue, 01 Jan 2030 00:00:00 GMT,")]
        [TestCase("Tue,  01 Jan 2030 00:00:00 GMT")]
        [TestCase("Tue, 01 Jan 30 00:00:00 GMT")]
        [TestCase("Tue, 30 Feb 2030 00:00:00 GMT")]
        [TestCase("Tue, 00 Jan 2030 00:00:00 GMT")]
        [TestCase("Tue, 01 Jan 2030 24:00:00 GMT")]
        [TestCase("Tue, 01 Jan 2030 00:60:00 GMT")]
        [TestCase("Tue, 01 Jan 2030 00:00:61 GMT")]
        [TestCase("Tue, 01 Jan 0000 00:00:00 GMT")]
        [TestCase("Tue, \u0660\u0661 Jan 2030 00:00:00 GMT")]
        [TestCase("Tues, 01-Jan-30 00:00:00 GMT")]
        [TestCase("Tuesday, 01-Jan-2030 00:00:00 GMT")]
        [TestCase("Tuesday, 01 Jan 30 00:00:00 GMT")]
        [TestCase("Tue Jan 1 00:00:00 2030")]
        [TestCase("Tue Jan  1 00:00:00 2030 GMT")]
        [TestCase("Tue Jan  1 00:00:00 30")]
        public void TryParse_RejectsEverythingElse(string value)
        {
            Assert.IsFalse(HttpDate.TryParse(value, ReferenceYear, out var parsed), value ?? "<null>");
            Assert.AreEqual(default(DateTimeOffset), parsed);
        }

        [TestCase(2026, "26", 2026)]
        [TestCase(2026, "76", 2076)]
        [TestCase(2026, "77", 1977)]
        [TestCase(2026, "94", 1994)]
        [TestCase(2026, "00", 2000)]
        [TestCase(2080, "10", 2110)]
        [TestCase(2080, "31", 2031)]
        public void TryParse_Rfc850TwoDigitYear_UsesTheFiftyYearRule(int referenceYear, string twoDigits, int year)
        {
            Assert.IsTrue(HttpDate.TryParse("Sunday, 06-Nov-" + twoDigits + " 08:49:37 GMT", referenceYear, out var parsed));
            Assert.AreEqual(year, parsed.Year, "RFC 9110 section 5.6.7: more than 50 years ahead is the previous century.");
        }

        [Test]
        public void TryParse_LeapSecond_IsReadAsTheLastSecondOfTheMinute()
        {
            Assert.IsTrue(HttpDate.TryParse("Sat, 31 Dec 2016 23:59:60 GMT", ReferenceYear, out var parsed));
            Assert.AreEqual(new DateTimeOffset(2016, 12, 31, 23, 59, 59, TimeSpan.Zero), parsed);
        }

        [Test]
        public void TryParseUtc_ReturnsUtcKind()
        {
            Assert.IsTrue(HttpDate.TryParseUtc("Sun, 06 Nov 1994 08:49:37 GMT", out var utc));
            Assert.AreEqual(DateTimeKind.Utc, utc.Kind);
            Assert.AreEqual(Expected.UtcDateTime, utc);
            Assert.IsFalse(HttpDate.TryParseUtc("2030-01-01", out _));
        }
    }
}
