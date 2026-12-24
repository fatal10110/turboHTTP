using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1011: the Monitor window shows a bounded preview of a captured body that is decoded from a bounded
    /// prefix, and copies the whole body with the export's redaction.
    /// </summary>
    public class MonitorBodyPreviewTests
    {
        private const string Secret = "pw-SECRET-1011";

        [Test]
        public void Preview_IsTheStartOfTheFullText_AtEveryCut()
        {
            // One to four byte sequences, so the byte cut and the character cut hit every position in them.
            var units = new[] { "a", "\u00e9", "\u20ac", "\ud83d\ude00", "a\u20ac\ud83d\ude00\u00e9" };
            foreach (var unit in units)
            {
                var body = Encoding.UTF8.GetBytes(Repeat(unit, 200));
                var evt = CreateEvent(body);
                var full = evt.GetResponseBodyAsString();
                for (int max = 1; max <= 40; max++)
                {
                    var expected = char.IsHighSurrogate(full[max - 1])
                        ? full.Substring(0, max - 1)
                        : full.Substring(0, max);

                    Assert.AreEqual(expected, evt.GetResponseBodyPreview(max, out var capped), unit + " cut at " + max);
                    Assert.IsTrue(capped);
                    Assert.AreEqual(expected, evt.GetRequestBodyPreview(max, out capped), unit + " cut at " + max);
                    Assert.IsTrue(capped);
                }
            }
        }

        [Test]
        public void Preview_ShortBody_IsTheFullTextAndNotCapped()
        {
            var body = Encoding.UTF8.GetBytes("0123456789");
            var evt = CreateEvent(body);
            Assert.AreEqual("0123456789", evt.GetResponseBodyPreview(10, out var capped));
            Assert.IsFalse(capped);
            Assert.AreEqual("012345678", evt.GetResponseBodyPreview(9, out capped));
            Assert.IsTrue(capped);

            // Cut at capture: the note stays part of the text.
            var truncated = CreateEvent(body, truncated: true, originalSize: 99);
            Assert.AreEqual(truncated.GetResponseBodyAsString(), truncated.GetResponseBodyPreview(1000, out capped));
            StringAssert.Contains("<Truncated: showing 10/99 bytes>", truncated.GetResponseBodyPreview(1000, out capped));
            Assert.IsFalse(capped);
        }

        [Test]
        public void Preview_BinaryAndNoteBodies_KeepTheirMarkers()
        {
            var binary = CreateEvent(new byte[5000]);
            Assert.AreEqual("<Binary Data: 5000 bytes>", binary.GetResponseBodyPreview(100, out var capped));
            Assert.IsFalse(capped);
            Assert.AreEqual("<Binary Data: 5000 bytes>", binary.GetRedactedResponseBodyAsString());

            var note = CreateEvent(Array.Empty<byte>(), note: "<stream body>");
            Assert.AreEqual("<stream body>", note.GetRequestBodyPreview(100, out capped));
            Assert.AreEqual("<stream body>", note.GetRedactedRequestBodyAsString());
            Assert.AreEqual(string.Empty, note.GetResponseBodyPreview(100, out capped));
            Assert.AreEqual(string.Empty, note.GetRedactedResponseBodyAsString());
        }

        // CoreCLR only: the counter reads 0 on Unity's Mono and can crash an IL2CPP player below Unity 6 (#414, #426).
#if NETCOREAPP
        [Test]
        public void Preview_LargeBody_DecodesOnlyABoundedPrefix()
        {
            var body = new byte[5 * 1024 * 1024];
            body.AsSpan().Fill((byte)'x');
            var evt = CreateEvent(body);
            evt.GetResponseBodyPreview(16000, out _); // warm up

            var start = GC.GetAllocatedBytesForCurrentThread();
            var text = evt.GetResponseBodyPreview(16000, out var capped);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;

            Assert.AreEqual(16000, text.Length);
            Assert.IsTrue(capped);
            Assert.That(allocated, Is.LessThan(512 * 1024), "the whole body would take 10 MB");
        }
#endif

        [Test]
        public void CopyText_IsTheWholeBody_WithSensitiveFieldsRedacted()
        {
            // Captured with redaction off, the secret far behind anything a preview shows.
            var filler = Repeat("y", 50000);
            var body = Encoding.UTF8.GetBytes("{\"filler\":\"" + filler + "\",\"password\":\"" + Secret + "\",\"end\":1}");
            var evt = CreateEvent(body, contentType: "application/json");

            var expected = "{\"filler\":\"" + filler + "\",\"password\":\"" + RedactionPolicy.RedactedValue + "\",\"end\":1}";
            Assert.AreEqual(expected, evt.GetRedactedRequestBodyAsString());
            Assert.AreEqual(expected, evt.GetRedactedResponseBodyAsString());

            // A JSON prefix cannot be parsed, so it cannot be shown to be free of secrets.
            var truncated = CreateEvent(body, contentType: "application/json", truncated: true, originalSize: 90000);
            Assert.That(truncated.GetRedactedResponseBodyAsString(), Does.StartWith(RedactionPolicy.RedactedValue));
            Assert.That(truncated.GetRedactedResponseBodyAsString(), Does.Not.Contain(Secret));
        }

        private static string Repeat(string unit, int count)
        {
            return new StringBuilder(unit.Length * count).Insert(0, unit, count).ToString();
        }

        private static HttpMonitorEvent CreateEvent(
            byte[] body,
            string contentType = "text/plain",
            bool truncated = false,
            int originalSize = 0,
            string note = "")
        {
            var headers = new Dictionary<string, string> { { "Content-Type", contentType } };
            var size = originalSize > 0 ? originalSize : body.Length;
            return new HttpMonitorEvent(
                id: "evt",
                timestamp: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                method: "POST",
                url: "https://api.example.test/items",
                requestHeaders: headers,
                requestBody: body,
                requestBodyCaptureNote: note,
                originalRequestBodySize: size,
                isRequestBodyTruncated: truncated,
                isRequestBodyBinary: false,
                statusCode: 200,
                statusText: "OK",
                responseHeaders: headers,
                responseBody: body,
                originalResponseBodySize: size,
                isResponseBodyTruncated: truncated,
                isResponseBodyBinary: false,
                elapsedTime: TimeSpan.FromMilliseconds(5),
                timeline: new List<HttpMonitorTimelineEvent>(),
                error: string.Empty,
                errorType: null,
                failureKind: HttpMonitorFailureKind.None);
        }
    }
}
