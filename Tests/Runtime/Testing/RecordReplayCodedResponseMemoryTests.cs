#if NETCOREAPP
using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;
using TurboHTTP.Tests.WebSocket;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Memory of Record mode when a content-coded response is decoded for redaction (#1846): the received body and two
    /// copies of the decoded one (pooled segments with the exact array, then the exact array with the redacted one).
    /// Measured with <see cref="HeldBytesMeter"/> and compiled for .NET only, like
    /// <see cref="RecordReplayRedactionMemoryTests"/>.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayCodedResponseMemoryTests
    {
        private const int BodySize = 512 * 1024;

        // The pooled read chunk, the unused end of the last segment, the inflater, headers, keys and state machines.
        private const int Overhead = 64 * 1024;

        private const string Secret = "SECRET-VALUE-4c1d";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(
                TestTempPath.Root, "turbohttp-rr-coded-memory-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void GzipJsonResponse_HoldsReceivedBodyAndTwoDecodedCopies([Values] bool streamed)
        {
            AssertPeak("application/json", Json(), streamed);
        }

        [Test]
        public void GzipFormResponse_HoldsReceivedBodyAndTwoDecodedCopies([Values] bool streamed)
        {
            AssertPeak("application/x-www-form-urlencoded", Form(), streamed);
        }

        [Test]
        public void GzipMultipartResponse_HoldsReceivedBodyAndTwoDecodedCopies([Values] bool streamed)
        {
            AssertPeak("multipart/form-data; boundary=sep", Multipart(), streamed);
        }

        [Test]
        public void DecodedBodyOverMaxRecordBytes_IsNotDecodedToTheEnd()
        {
            const int max = 64 * 1024;
            var encoded = Gzip(new byte[8 * 1024 * 1024]);
            Assert.Less(encoded.Length, max, "test premise: only the decoded body is over the limit");

            using var transport = Recorder("application/json", encoded, streamed: false, max);
            using var meter = new HeldBytesMeter();
            long maxPeak = encoded.Length + max + Overhead;
            Measure(transport, meter, maxPeak);

            var save = Assert.Throws<InvalidOperationException>(transport.SaveRecordings);
            StringAssert.Contains("the decoded gzip body exceeds", save.Message);
            Assert.LessOrEqual(meter.Peak, maxPeak, "peak bytes rented and allocated");
        }

        private void AssertPeak(string contentType, byte[] payload, bool streamed)
        {
            var encoded = Gzip(payload);
            using var transport = Recorder(
                contentType, encoded, streamed, RecordReplayTransport.DefaultMaxRecordBytes);
            using var meter = new HeldBytesMeter();
            long maxPeak = encoded.Length + 2L * payload.Length + Overhead;
            Measure(transport, meter, maxPeak);

            TestContext.WriteLine(
                $"[#1846] gzip {contentType}, {encoded.Length} bytes received, {payload.Length} decoded, streamed " +
                $"{streamed}: peak {meter.Peak} bytes rented and allocated " +
                $"({(double)(meter.Peak - encoded.Length) / payload.Length:0.000}x decoded beside the received body)");

            transport.SaveRecordings();
            var text = Encoding.UTF8.GetString(StoredBodies.Read(_path)["https://memory.example.test/0"]);
            Assert.IsFalse(text.Contains(Secret), "test premise: the body is redacted");
            Assert.Greater(text.Length, payload.Length * 9 / 10, "test premise: the rest of the body is kept");

            Assert.LessOrEqual(meter.Peak, maxPeak, "peak bytes rented and allocated");
        }

        private RecordReplayTransport Recorder(string contentType, byte[] encoded, bool streamed, long maxRecordBytes)
        {
            return new RecordReplayTransport(
                new CodedResponseTransport(contentType, "gzip", encoded, streamed),
                new RecordReplayTransportOptions
                {
                    Mode = RecordReplayMode.Record,
                    RecordingPath = _path,
                    MaxRecordBytes = maxRecordBytes,
                    AutoFlushOnDispose = false
                });
        }

        // Until a run is within the bound, at most 20 times: see the meter.
        private static void Measure(RecordReplayTransport transport, HeldBytesMeter meter, long maxPeak)
        {
            for (int attempt = 0; attempt < 20 && (attempt == 0 || meter.Peak > maxPeak); attempt++)
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://memory.example.test/" + attempt));
                var context = new RequestContext(request);

                meter.StartOnThisThread();
                var dispatch = transport.DispatchAsync(
                    request, new CodedResponseTransport.DisposingHandler(), context, CancellationToken.None);
                meter.Stop();

                Assert.IsTrue(dispatch.IsCompletedSuccessfully, "test premise: the exchange runs on this thread");
            }
        }

        private static byte[] Gzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
                gzip.Write(data, 0, data.Length);
            return output.ToArray();
        }

        private static byte[] Json()
        {
            var json = new StringBuilder("[");
            for (int i = 0; json.Length < BodySize; i++)
            {
                json.Append(i == 0 ? "" : ",")
                    .Append("{\"id\":").Append(i)
                    .Append(",\"score\":").Append((i * 0.37).ToString("R", CultureInfo.InvariantCulture))
                    .Append(",\"tags\":[\"a\",\"b\",true,null],\"session\":{\"Access-Token\":\"").Append(Secret)
                    .Append("\",\"device\":\"unit\\ntest\"}}");
            }

            return Encoding.UTF8.GetBytes(json.Append(']').ToString());
        }

        private static byte[] Form()
        {
            var form = new StringBuilder("grant_type=password&password=" + Secret);
            for (int i = 0; form.Length < BodySize; i++)
                form.Append("&user%5B").Append(i).Append("%5D=a+value%20of+some+length");
            return Encoding.UTF8.GetBytes(form.ToString());
        }

        private static byte[] Multipart()
        {
            return Encoding.UTF8.GetBytes(
                "--sep\r\nContent-Disposition: form-data; name=\"password\"\r\n\r\n" + Secret + "\r\n" +
                "--sep\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\n" +
                new string('x', BodySize) + "\r\n--sep--\r\n");
        }
    }
}
#endif
