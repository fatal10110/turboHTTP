using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>#1872: the error body copy redacts a form whose Content-Type is missing or names no media type.</summary>
    [TestFixture]
    public sealed class JsonErrorUntypedFormTests
    {
        private const string Secret = "SECRET-VALUE-1872";

        [Test]
        public void Form_WithoutAMediaType_IsRedacted([Values(null, "form")] string contentType)
        {
            Assert.AreEqual(
                "user=a&password=[REDACTED]&access%5Ftoken=[REDACTED]",
                ErrorBody("user=a&password=" + Secret + "&access%5Ftoken=" + Secret, contentType));
        }

        // Before the form was recognised, this was text, whose URLs lose every query value.
        [Test]
        public void Form_WithoutContentType_StillHasItsUrlsRedacted()
        {
            var body = ErrorBody(
                "next=https://bob:" + Secret + "@host/cb?state=" + Secret + "&password=" + Secret, null);

            StringAssert.StartsWith("next=https://", body);
            StringAssert.Contains("state=[REDACTED]", body);
            StringAssert.DoesNotContain(Secret, body);
        }

        [TestCase("a=1&b=2")]
        [TestCase("The password=x is wrong")]
        public void OtherText_WithoutContentType_IsKept(string text)
        {
            Assert.AreEqual(text, ErrorBody(text, null));
        }

        private static string ErrorBody(string body, string contentType)
        {
            var headers = new HttpHeaders();
            if (contentType != null)
                headers.Set("Content-Type", contentType);
            return AssertAsync.ThrowsAsync<UHttpException>(() => Task.Run(async () =>
            {
                var transport = new MockTransport(HttpStatusCode.BadRequest, headers, Encoding.UTF8.GetBytes(body));
                using var client = new UHttpClient(new UHttpClientOptions { Transport = transport });
                await client.GetJsonAsync<Dictionary<string, object>>("https://api.example.com/items");
            })).HttpError.ResponseBody;
        }
    }
}
