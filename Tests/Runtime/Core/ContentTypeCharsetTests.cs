using System;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #579: <see cref="UHttpResponse.GetContentEncoding"/> parses the Content-Type parameters
    /// (RFC 9110 Sections 8.3.1, 8.3.2, 5.6.4) instead of searching for the substring "charset".
    /// </summary>
    public class ContentTypeCharsetTests
    {
        private const int Utf8 = 65001;
        private const int Utf16 = 1200;
        private const int Latin1 = 28591;

        [TestCase("multipart/mixed; boundary=\"x;charset=utf-16\"; charset=utf-8", Utf8)]
        [TestCase("multipart/mixed; boundary=\"x;charset=utf-16\"", Utf8)]
        [TestCase("application/json; profile=\"https://example/charset=utf-16\"", Utf8)]
        [TestCase("text/plain; x-charset=utf-16", Utf8)]
        [TestCase("text/plain; x-charset=utf-16; charset=iso-8859-1", Latin1)]
        [TestCase("text/plain; charset=\"iso-8859-1\"", Latin1)]
        [TestCase("text/plain; Charset=ISO-8859-1", Latin1)]
        [TestCase("text/plain; CHARSET=\"utf-16\"", Utf16)]
        [TestCase("text/plain; charset=\"utf\\-16\"", Utf16)]
        [TestCase("text/plain; format=flowed; charset=utf-16", Utf16)]
        [TestCase("text/plain;charset=utf-16;format=flowed", Utf16)]
        [TestCase("text/plain; charset=utf-16; charset=iso-8859-1", Utf16)]
        [TestCase("text/plain; charset=\"utf-16\" ", Utf16)]
        [TestCase("text/plain; charset=\"utf-16", Utf8)]
        [TestCase("text/plain; charset=", Utf8)]
        [TestCase("text/plain; charset", Utf8)]
        [TestCase("text/plain; charset=no-such-charset", Utf8)]
        [TestCase("text/plain", Utf8)]
        public void GetContentEncoding_ParsesCharsetParameter(string contentType, int expectedCodePage)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", contentType);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/charset"));
            using var response = new UHttpResponse(HttpStatusCode.OK, headers, ReadOnlyMemory<byte>.Empty, TimeSpan.Zero, request);

            Encoding encoding = response.GetContentEncoding();

            Assert.AreEqual(expectedCodePage, encoding.CodePage, contentType);
        }
    }
}
