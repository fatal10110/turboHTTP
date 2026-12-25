using System;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity;

namespace TurboHTTP.Tests.Decoders
{
    /// <summary>
    /// #1903: a Content-Length is 1*DIGIT (RFC 9110 section 8.6), so the texture size limit reads digits only.
    /// Whether a signed value was a number depended on the plus sign of the current culture.
    /// </summary>
    [TestFixture]
    public class TextureContentLengthGrammarTests
    {
        private const int Limit = 1024;

        [Test]
        public void DigitsOverTheLimit_AreRejectedByTheHeader()
        {
            using var response = Response("2048");

            var error = Assert.Throws<InvalidOperationException>(
                () => Texture2DHandler.PrepareDecodeInput(response, Options()));

            StringAssert.Contains("Content-Length", error.Message);
        }

        [Test]
        public void SignedValue_IsNoContentLength_AndTheBodyItselfIsMeasured()
        {
            using var response = Response("+2048");

            var input = Texture2DHandler.PrepareDecodeInput(response, Options());

            Assert.AreEqual(response.Body.Length, input.ImageBytes.Length);
        }

        private static TextureOptions Options() => new TextureOptions { MaxSourceBytes = Limit };

        // A PNG header that declares 1x1, well under the limits.
        private static UHttpResponse Response(string contentLength)
        {
            var body = new byte[64];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 1, 0, 0, 0, 1 }
                .CopyTo(body, 0);

            var headers = new HttpHeaders();
            headers.Set("Content-Type", "image/png");
            headers.Set("Content-Length", contentLength);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/image.png"));
            return new UHttpResponse(HttpStatusCode.OK, headers, body, TimeSpan.Zero, request);
        }
    }
}
