using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>#1872: the monitor redacts JSON and form bodies whose Content-Type is missing or names no media type.</summary>
    [TestFixture]
    public sealed class MonitorUntypedBodyTests
    {
        private const string Secret = "SECRET-VALUE-1872";

        [Test]
        public void Form_WithoutAMediaType_IsRedacted([Values(null, "", "form", "form, x")] string contentType)
        {
            Assert.AreEqual(
                "user=a&password=%5BREDACTED%5D&p%61ssword=%5BREDACTED%5D",
                Redact("user=a&password=" + Secret + "&p%61ssword=" + Secret, contentType));
        }

        [Test]
        public void Json_WhoseContentTypeNamesNoMediaType_IsRedacted([Values("json", "json; charset=utf-8", ",")] string contentType)
        {
            Assert.AreEqual(
                "{\"access_token\":\"[REDACTED]\"}", Redact("{\"access_token\":\"" + Secret + "\"}", contentType));
        }

        [Test]
        public void TruncatedForm_WithoutContentType_IsRedacted()
        {
            Assert.AreEqual("a=1&password=%5BREDACTED%5D", Redact("a=1&password=SECR", null, isTruncated: true));
        }

        [Test]
        public void Form_WithoutContentType_UnderAContentCoding_IsReplaced()
        {
            Assert.AreEqual("[REDACTED]", Redact("password=" + Secret, null, contentEncoding: "br"));
        }

        [TestCase(null, "a=1&b=2")]
        [TestCase("json", "a=1&b=2")]
        [TestCase(null, "The password=x is wrong")]
        [TestCase(null, "\u0001&password=x")]
        [TestCase(null, "password=x\0")]
        [TestCase("text/plain", "password=x")]
        public void OtherBody_IsKept(string contentType, string body)
        {
            Assert.IsNull(Redact(body, contentType));
        }

        // Null when the body is kept as it is.
        private static string Redact(
            string body, string contentType, bool isTruncated = false, string contentEncoding = null)
        {
            var headers = new Dictionary<string, string>();
            if (contentType != null)
                headers["Content-Type"] = contentType;
            if (contentEncoding != null)
                headers["Content-Encoding"] = contentEncoding;
            return MonitorBodyRedaction.TryRedact(
                Encoding.UTF8.GetBytes(body), headers, isTruncated, int.MaxValue, out var redacted)
                ? Encoding.UTF8.GetString(redacted)
                : null;
        }
    }
}
