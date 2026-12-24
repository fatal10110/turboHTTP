#if NETCOREAPP
using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;
using TurboHTTP.Tests.WebSocket;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Memory of Record mode when the stored body is a redacted one (#1791): the received array and the redacted one,
    /// and nothing else that grows with the body. <see cref="HeldBytesMeter"/> counts every heap byte the thread
    /// allocates, garbage included, so a string or a tree node per field would show. Compiled for .NET only, like
    /// <see cref="RecordReplayMemoryTests"/>.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayRedactionMemoryTests
    {
        private const int BodySize = 512 * 1024;

        // The 16 KiB drain chunk, the unused end of the last drain segment, headers, keys and state machines.
        private const int Overhead = 64 * 1024;

        private const string Secret = "SECRET-VALUE-4c1d";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(
                TestTempPath.Root, "turbohttp-rr-redaction-memory-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void RedactedJsonResponse_IsHeldAtMostTwice([Values] bool streamed)
        {
            AssertPeak("application/json", JsonRecords(), streamed);
        }

        [Test]
        public void RedactedJsonMapResponse_IsHeldAtMostTwice([Values] bool streamed)
        {
            // One object with thousands of members: the names are checked for duplicates.
            AssertPeak("application/json", JsonMap(), streamed);
        }

        [Test]
        public void RedactedFormResponse_IsHeldAtMostTwice([Values] bool streamed)
        {
            AssertPeak("application/x-www-form-urlencoded", Form(), streamed);
        }

        [Test]
        public void RedactedMultipartResponse_IsHeldAtMostTwice([Values] bool streamed)
        {
            AssertPeak("multipart/form-data; boundary=sep", Multipart(), streamed);
        }

        private void AssertPeak(string contentType, byte[] payload, bool streamed)
        {
            using var transport = new RecordReplayTransport(
                new BodyTransport(contentType, payload, streamed),
                new RecordReplayTransportOptions
                {
                    Mode = RecordReplayMode.Record,
                    RecordingPath = _path,
                    AutoFlushOnDispose = false
                });
            using var meter = new HeldBytesMeter();
            long maxPeak = 2L * payload.Length + Overhead;

            // Until a run is within the bound, at most 20 times: see the meter.
            for (int attempt = 0; attempt < 20 && (attempt == 0 || meter.Peak > maxPeak); attempt++)
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://memory.example.test/" + attempt));
                var context = new RequestContext(request);

                meter.StartOnThisThread();
                var dispatch = transport.DispatchAsync(
                    request, new DisposingHandler(), context, CancellationToken.None);
                meter.Stop();

                Assert.IsTrue(dispatch.IsCompletedSuccessfully, "test premise: the exchange runs on this thread");
            }

            TestContext.WriteLine(
                $"[#1791] {contentType}, {payload.Length} bytes, streamed {streamed}: peak {meter.Peak} bytes rented " +
                $"and allocated ({(double)meter.Peak / payload.Length:0.000}x)");

            transport.SaveRecordings();
            var stored = StoredBodies.Read(_path);
            var text = Encoding.UTF8.GetString(stored["https://memory.example.test/0"]);
            Assert.IsFalse(text.Contains(Secret), "test premise: the body is redacted");
            Assert.Greater(text.Length, payload.Length * 9 / 10, "test premise: the rest of the body is kept");

            Assert.LessOrEqual(meter.Peak, maxPeak, "peak bytes rented and allocated");
        }

        private static byte[] JsonRecords()
        {
            var json = new StringBuilder("[");
            for (int i = 0; json.Length < BodySize; i++)
            {
                json.Append(i == 0 ? "" : ",")
                    .Append("{\"id\":").Append(i)
                    .Append(",\"name\":\"User \\u00e9 \u041f\u0440\u0438\u0432\u0435\u0442 ").Append(i)
                    .Append("\",\"score\":").Append((i * 0.37).ToString("R", CultureInfo.InvariantCulture))
                    .Append(",\"tags\":[\"a\",\"b\",true,null],\"session\":{\"Access-Token\":\"").Append(Secret)
                    .Append("\",\"device\":\"unit\\ntest\"}}");
            }

            return Encoding.UTF8.GetBytes(json.Append(']').ToString());
        }

        private static byte[] JsonMap()
        {
            var json = new StringBuilder("{\"password\":\"" + Secret + "\"");
            for (int i = 0; json.Length < BodySize; i++)
                json.Append(",\"item-").Append(i).Append("\":{\"state\":\"ready\",\"weight\":").Append(i % 97).Append('}');
            return Encoding.UTF8.GetBytes(json.Append('}').ToString());
        }

        private static byte[] Form()
        {
            var form = new StringBuilder("grant_type=password&password=" + Secret);
            for (int i = 0; form.Length < BodySize; i++)
            {
                form.Append("&user%5B").Append(i).Append("%5D=a+value%20of+some+length")
                    .Append("&line+").Append(i).Append("=1&access_token=").Append(Secret);
            }

            return Encoding.UTF8.GetBytes(form.ToString());
        }

        private static byte[] Multipart()
        {
            return Encoding.UTF8.GetBytes(
                "--sep\r\nContent-Disposition: form-data; name=\"password\"\r\n\r\n" + Secret + "\r\n" +
                "--sep\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\n" +
                new string('x', BodySize) + "\r\n--sep--\r\n");
        }

        private sealed class BodyTransport : IHttpTransport
        {
            private readonly string _contentType;
            private readonly byte[] _payload;
            private readonly bool _streamed;

            internal BodyTransport(string contentType, byte[] payload, bool streamed)
            {
                _contentType = contentType;
                _payload = payload;
                _streamed = streamed;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", _contentType);
                return handler.OnResponseStartAsync(
                    (int)HttpStatusCode.OK,
                    headers,
                    new RecordReplayTestBodySource(_payload, _streamed, chunkSize: 16 * 1024),
                    context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        private sealed class DisposingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
#endif
