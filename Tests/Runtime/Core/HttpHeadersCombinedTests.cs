using System;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #524: <see cref="HttpHeaders.GetCombined"/> joins every field line of a list-based field in order
    /// with ", " (RFC 9110 Section 5.3) and refuses Set-Cookie.
    /// </summary>
    public class HttpHeadersCombinedTests
    {
        [Test]
        public void GetCombined_SeveralFieldLines_JoinsInOrderWithCommaSpace()
        {
            var headers = new HttpHeaders();
            headers.Add("Cache-Control", "no-cache");
            headers.Add("cache-control", "max-age=0");
            headers.Add("CACHE-CONTROL", "private, no-store");

            Assert.AreEqual("no-cache, max-age=0, private, no-store", headers.GetCombined("Cache-Control"));
            Assert.AreEqual("no-cache", headers.Get("Cache-Control"), "Get stays the first field line");
        }

        [Test]
        public void GetCombined_SingleFieldLine_ReturnsItUnchanged()
        {
            var headers = new HttpHeaders();
            headers.Set("Vary", "Accept-Encoding");

            Assert.AreEqual("Accept-Encoding", headers.GetCombined("vary"));
        }

        [Test]
        public void GetCombined_AbsentField_ReturnsNull()
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "text/plain");

            Assert.IsNull(headers.GetCombined("Content-Encoding"));
            Assert.IsNull(HttpHeaders.Empty.GetCombined("Vary"));
        }

        [Test]
        public void GetCombined_EmptyFieldLine_KeptAsEmptyListElement()
        {
            var headers = new HttpHeaders();
            headers.Add("Accept", "text/html");
            headers.Add("Accept", "");

            Assert.AreEqual("text/html, ", headers.GetCombined("Accept"));
        }

        [TestCase("Set-Cookie")]
        [TestCase("set-cookie")]
        public void GetCombined_SetCookie_Throws(string name)
        {
            var headers = new HttpHeaders();
            headers.Add("Set-Cookie", "a=1; Expires=Wed, 21 Oct 2015 07:28:00 GMT");
            headers.Add("Set-Cookie", "b=2");

            Assert.Throws<ArgumentException>(() => headers.GetCombined(name));
            Assert.AreEqual(2, headers.GetValues("Set-Cookie").Count);
        }

        [Test]
        public void GetCombined_NullName_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new HttpHeaders().GetCombined(null));
        }
    }
}
