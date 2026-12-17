using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// #1227: the JSON helpers keep a bounded, redacted copy of a non-2xx body on the
    /// <see cref="UHttpException"/> they throw (<see cref="UHttpError.ResponseBody"/>).
    /// </summary>
    [TestFixture]
    public class JsonErrorBodyTests
    {
        private static HttpHeaders ContentType(string value)
        {
            var headers = new HttpHeaders();
            if (value != null)
                headers.Set("Content-Type", value);
            return headers;
        }

        // Bounds documented on UHttpError.ResponseBody (JsonErrorBody is internal to TurboHTTP.JSON).
        private const int MaxResponseBodyChars = 4096;
        private const int MaxRedactedInputBytes = 64 * 1024;
        private const string TruncationMarker = "...[truncated]";

        private static UHttpException SendGet(HttpStatusCode status, HttpHeaders headers, string body)
        {
            return SendGetBytes(status, headers, body == null ? null : Encoding.UTF8.GetBytes(body));
        }

        private static UHttpException SendGetBytes(HttpStatusCode status, HttpHeaders headers, byte[] body)
        {
            return AssertAsync.ThrowsAsync<UHttpException>(() => Task.Run(async () =>
            {
                var transport = new MockTransport(status, headers, body);
                using var client = new UHttpClient(new UHttpClientOptions { Transport = transport });
                await client.GetJsonAsync<Dictionary<string, object>>("https://api.example.com/items");
            }));
        }

        [Test]
        public void GetJsonAsync_NonSuccess_ExceptionCarriesRedactedJsonBody()
        {
            var ex = SendGet(
                HttpStatusCode.BadRequest,
                ContentType("application/problem+json; charset=utf-8"),
                "{\"error\":\"invalid_grant\",\"access_token\":\"tok-123\",\"nested\":{\"Client-Secret\":\"s3cr3t\",\"detail\":\"bad\"}," +
                "\"items\":[{\"password\":\"hunter2\"}]}");

            Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
            Assert.AreEqual(HttpStatusCode.BadRequest, ex.HttpError.StatusCode);
            StringAssert.Contains("HTTP request failed with status 400", ex.Message);
            var body = ex.HttpError.ResponseBody;
            Assert.IsNotNull(body);
            StringAssert.Contains("\"error\":\"invalid_grant\"", body);
            StringAssert.Contains("\"detail\":\"bad\"", body);
            StringAssert.Contains("\"access_token\":\"[REDACTED]\"", body);
            StringAssert.Contains("\"Client-Secret\":\"[REDACTED]\"", body);
            StringAssert.Contains("\"password\":\"[REDACTED]\"", body);
            StringAssert.DoesNotContain("tok-123", body);
            StringAssert.DoesNotContain("s3cr3t", body);
            StringAssert.DoesNotContain("hunter2", body);
            StringAssert.DoesNotContain("tok-123", ex.ToString());
        }

        [Test]
        public void PostJsonAsync_NonSuccess_ExceptionCarriesBody()
        {
            var ex = AssertAsync.ThrowsAsync<UHttpException>(() => Task.Run(async () =>
            {
                var transport = new MockTransport(
                    HttpStatusCode.UnprocessableEntity,
                    ContentType("application/json"),
                    Encoding.UTF8.GetBytes("{\"message\":\"name is required\"}"));
                using var client = new UHttpClient(new UHttpClientOptions { Transport = transport });
                await client.PostJsonAsync<Dictionary<string, object>, Dictionary<string, object>>(
                    "https://api.example.com/items",
                    new Dictionary<string, object> { { "name", "" } });
            }));

            Assert.AreEqual("{\"message\":\"name is required\"}", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_LongTextBody_IsTruncatedAndUrlQueryRedacted()
        {
            var text = "upstream failed at https://backend.example.com/cb?token=abc123 " + new string('x', 10000);
            var ex = SendGet(HttpStatusCode.BadGateway, ContentType("text/plain"), text);

            var body = ex.HttpError.ResponseBody;
            Assert.AreEqual(MaxResponseBodyChars + TruncationMarker.Length, body.Length);
            StringAssert.EndsWith(TruncationMarker, body);
            StringAssert.DoesNotContain("abc123", body);
            StringAssert.StartsWith("upstream failed at https://backend.example.com/cb?token=[REDACTED]", body);
        }

        [Test]
        public void GetJsonAsync_FormBody_SensitiveFieldsRedacted()
        {
            var ex = SendGet(
                HttpStatusCode.Unauthorized,
                ContentType("application/x-www-form-urlencoded"),
                "error=denied&refresh_token=r-1&X-Amz-Signature=sig-2");

            Assert.AreEqual("error=denied&refresh_token=[REDACTED]&X-Amz-Signature=[REDACTED]", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_UnredactableBodies_BecomePlaceholder()
        {
            // Declared JSON that does not parse, a binary media type, a remaining content coding.
            Assert.AreEqual("[REDACTED]", SendGet(HttpStatusCode.BadRequest, ContentType("application/json"),
                "{\"access_token\":\"tok-1\"").HttpError.ResponseBody);
            Assert.AreEqual("[REDACTED]", SendGet(HttpStatusCode.BadRequest, ContentType("application/octet-stream"),
                "secret-bytes").HttpError.ResponseBody);

            var gzip = ContentType("application/json");
            gzip.Set("Content-Encoding", "gzip");
            Assert.AreEqual("[REDACTED]", SendGet(HttpStatusCode.BadRequest, gzip, "{\"a\":1}").HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_InvalidUtf8OrTooLarge_BecomesPlaceholder()
        {
            Assert.AreEqual("[REDACTED]", SendGetBytes(
                HttpStatusCode.BadRequest, ContentType("text/plain"), new byte[] { 0x7B, 0xFF, 0xFE, 0x7D }).HttpError.ResponseBody);

            // Over the 64 KiB redaction bound: dropped as a whole rather than cut and kept.
            var large = new byte[MaxRedactedInputBytes + 1];
            for (int i = 0; i < large.Length; i++)
                large[i] = (byte)'a';
            Assert.AreEqual("[REDACTED]", SendGetBytes(HttpStatusCode.BadRequest, ContentType("text/plain"), large).HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_NoContentTypeJsonLookingBody_IsRedactedAsJson()
        {
            var ex = SendGet(HttpStatusCode.Forbidden, ContentType(null), "  {\"apiKey\":\"k-9\",\"reason\":\"quota\"}");

            Assert.AreEqual("{\"apiKey\":\"[REDACTED]\",\"reason\":\"quota\"}", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_TextJsonContentType_IsRedactedAsJson()
        {
            var ex = SendGet(HttpStatusCode.BadRequest, ContentType("text/json; charset=utf-8"),
                "{\"access_token\":\"abc\",\"reason\":\"bad\"}");

            Assert.AreEqual("{\"access_token\":\"[REDACTED]\",\"reason\":\"bad\"}", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_SeveralMediaTypesInOneValue_FailsClosed()
        {
            var ex = SendGet(HttpStatusCode.BadRequest, ContentType("text/plain, application/json"),
                "{\"access_token\":\"abc\"}");

            Assert.AreEqual("[REDACTED]", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_SeveralContentTypeLines_FailsClosed()
        {
            var headers = new HttpHeaders();
            headers.Add("Content-Type", "text/plain");
            headers.Add("Content-Type", "application/json");

            var ex = SendGet(HttpStatusCode.BadRequest, headers, "{\"access_token\":\"abc\"}");

            Assert.AreEqual("[REDACTED]", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_ContentTypeParameterWithComma_IsStillOneMediaType()
        {
            var ex = SendGet(HttpStatusCode.BadRequest, ContentType("application/json; profile=\"a,b\""),
                "{\"password\":\"p\",\"reason\":\"bad\"}");

            Assert.AreEqual("{\"password\":\"[REDACTED]\",\"reason\":\"bad\"}", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_TextPlainJsonLookingBody_IsRedactedAsJson()
        {
            var ex = SendGet(HttpStatusCode.Unauthorized, ContentType("text/plain"),
                "{\"access_token\":\"abc\",\"reason\":\"expired\"}");

            Assert.AreEqual("{\"access_token\":\"[REDACTED]\",\"reason\":\"expired\"}", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_XmlLabelledJsonLookingBodyThatDoesNotParse_FailsClosed()
        {
            var ex = SendGet(HttpStatusCode.BadRequest, ContentType("application/xml"),
                "{\"access_token\":\"abc\"");

            Assert.AreEqual("[REDACTED]", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_SecondContentEncodingLine_FailsClosed()
        {
            var headers = ContentType("text/plain");
            headers.Add("Content-Encoding", "identity");
            headers.Add("Content-Encoding", "gzip");

            var ex = SendGet(HttpStatusCode.BadRequest, headers, "plain words");

            Assert.AreEqual("[REDACTED]", ex.HttpError.ResponseBody);
        }

        [Test]
        public void GetJsonAsync_NonSuccessWithEmptyBody_ResponseBodyIsNull()
        {
            var ex = SendGet(HttpStatusCode.NotFound, null, null);

            Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
            Assert.IsNull(ex.HttpError.ResponseBody);
        }

        [Test]
        public void EnsureSuccessStatusCode_OnResponse_StillCarriesNoBody()
        {
            // Only the JSON helpers attach the copy; the Core method is unchanged.
            var response = new UHttpResponse(
                HttpStatusCode.BadRequest,
                ContentType("application/json"),
                Encoding.UTF8.GetBytes("{\"a\":1}"),
                TimeSpan.Zero,
                new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.com/")));

            var ex = Assert.Throws<UHttpException>(() => response.EnsureSuccessStatusCode());
            Assert.IsNull(ex.HttpError.ResponseBody);
        }

        [Test]
        public void SensitiveNames_MatchTheMonitorBodyRedaction()
        {
            // Every name the HTTP Monitor redacts in a JSON body is redacted here too.
            var json = new StringBuilder("{");
            foreach (var name in MonitorBodyRedaction.DefaultJsonFieldNames)
                json.Append('"').Append(name).Append("\":\"leak-").Append(name).Append("\",");
            json.Append("\"keep\":\"visible\"}");
            var jsonBody = SendGet(HttpStatusCode.BadRequest, ContentType("application/json"), json.ToString()).HttpError.ResponseBody;
            StringAssert.DoesNotContain("leak-", jsonBody);
            StringAssert.Contains("\"keep\":\"visible\"", jsonBody);

            // Form fields: the JSON names and the query-parameter names.
            var form = new StringBuilder();
            foreach (var name in MonitorBodyRedaction.DefaultQueryParameterNames)
                form.Append(name).Append("=leak-").Append(name).Append('&');
            foreach (var name in MonitorBodyRedaction.DefaultJsonFieldNames)
                form.Append(name).Append("=leak-").Append(name).Append('&');
            form.Append("keep=visible");
            var formBody = SendGet(HttpStatusCode.BadRequest, ContentType("application/x-www-form-urlencoded"), form.ToString())
                .HttpError.ResponseBody;
            StringAssert.DoesNotContain("leak-", formBody);
            StringAssert.EndsWith("keep=visible", formBody);
        }
    }
}
