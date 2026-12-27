using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// A content-coded response that Record mode decodes for redaction (#1846) is stored exactly as the same body sent
    /// without a coding, MaxRecordBytes limits the decoded size, a corrupt or cut coding fails closed, and the pooled
    /// buffers go back on each of these paths.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayCodedResponseTests
    {
        private const string Url = "https://coded.example.test/items";
        private const string Secret = "SECRET-VALUE-4c1d";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            PoolLeakCheck.DrainFinalizers(); // the pool counters are process-wide (#1988)
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-coded-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void CodedJson_IsStoredLikeTheIdentityBody(
            [Values("gzip", "deflate", "deflate, x-gzip")] string coding,
            [Values(true, false)] bool withSecret)
        {
            var payload = Json(100 * 1000, withSecret);
            Assert.IsNull(Record(null, payload));
            var (expectedBody, expectedHeaders) = ReadEntry();

            Assert.IsNull(Record(coding, Encode(coding, payload)));
            var (body, headers) = ReadEntry();

            CollectionAssert.AreEqual(expectedBody, body);
            CollectionAssert.AreEqual(expectedHeaders, headers);
            CollectionAssert.Contains(headers, "Content-Length=" + body.Length);
            if (!withSecret)
                CollectionAssert.AreEqual(payload, body);
            StringAssert.DoesNotContain(Secret, Encoding.UTF8.GetString(body));
        }

        [Test]
        public void EmptyDecodedBody_IsStoredWithoutABody()
        {
            Assert.IsNull(Record("gzip", Encode("gzip", Array.Empty<byte>())));

            var (body, headers) = ReadEntry();
            Assert.IsNull(body);
            CollectionAssert.Contains(headers, "Content-Length=0");
        }

        [Test]
        public void DecodedBody_ExactlyMaxRecordBytes_IsRecorded()
        {
            var payload = Json(50 * 1000, withSecret: false);

            Assert.IsNull(Record("gzip", Encode("gzip", payload), payload.Length));

            CollectionAssert.AreEqual(payload, ReadEntry().Body);
        }

        [Test]
        public void DecodedBody_OverMaxRecordBytes_FailsTheRecording()
        {
            var payload = Json(50 * 1000, withSecret: true);

            var failure = Record("gzip", Encode("gzip", payload), payload.Length - 1);

            StringAssert.Contains("the decoded gzip body exceeds", failure);
            StringAssert.Contains("MaxRecordBytes", failure);
            Assert.IsFalse(File.Exists(_path));
        }

        [Test]
        public void CorruptCoding_FailsTheRecording([Values(0, 50 * 1000)] int validBytes)
        {
            var failure = Record("gzip", CorruptGzip(Json(100 * 1000, withSecret: true), validBytes));

            StringAssert.Contains("the gzip body could not be decoded for redaction", failure);
            StringAssert.DoesNotContain(Secret, failure);
            Assert.IsFalse(File.Exists(_path));
        }

        [Test]
        public void CutCoding_FailsTheRecording([Values("gzip", "deflate")] string coding)
        {
            var encoded = Encode(coding, Json(100 * 1000, withSecret: true));
            Array.Resize(ref encoded, encoded.Length / 2);

            var failure = Record(coding, encoded);

            StringAssert.Contains("the " + coding + " body could not be decoded for redaction", failure);
            StringAssert.DoesNotContain(Secret, failure);
            Assert.IsFalse(File.Exists(_path));
        }

        // Records one exchange and saves; returns why the save was refused, or null. Every pooled buffer must be back.
        private string Record(string coding, byte[] body, long maxRecordBytes = RecordReplayTransport.DefaultMaxRecordBytes)
        {
            File.Delete(_path);
            using var transport = new RecordReplayTransport(
                new CodedResponseTransport("application/json", coding, body, streamed: true),
                new RecordReplayTransportOptions
                {
                    Mode = RecordReplayMode.Record,
                    RecordingPath = _path,
                    MaxRecordBytes = maxRecordBytes,
                    AutoFlushOnDispose = false
                });
            var request = new UHttpRequest(HttpMethod.GET, new Uri(Url));
            var active = ByteArrayPool.GetDiagnostics().ActiveCount;

            AssertAsync.Run(() => transport.DispatchAsync(
                request, new CodedResponseTransport.DisposingHandler(), new RequestContext(request), CancellationToken.None));

            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "pooled buffers returned once");
            try
            {
                transport.SaveRecordings();
                return null;
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }

        private (byte[] Body, List<string> Headers) ReadEntry()
        {
            var root = (Dictionary<string, object>)new JsonReader(File.ReadAllText(_path), int.MaxValue).Parse();
            var entry = (Dictionary<string, object>)((List<object>)root["Entries"])[0];
            var headers = new List<string>();
            foreach (var header in (Dictionary<string, object>)entry["ResponseHeaders"])
                headers.Add(header.Key + "=" + string.Join("|", (List<object>)header.Value));
            var body = entry["ResponseBodyBase64"] as string;
            return (body == null ? null : Convert.FromBase64String(body), headers);
        }

        private static byte[] Json(int size, bool withSecret)
        {
            var random = new Random(1846);
            var noise = new byte[30];
            var json = new StringBuilder("[");
            for (int i = 0; json.Length < size; i++)
            {
                random.NextBytes(noise);
                json.Append(i == 0 ? "" : ", ")
                    .Append("{\"id\":").Append(i)
                    .Append(",\"data\":\"").Append(Convert.ToBase64String(noise)).Append('"');
                if (withSecret)
                    json.Append(",\"access_token\":\"").Append(Secret).Append('"');
                json.Append('}');
            }

            return Encoding.UTF8.GetBytes(json.Append(']').ToString());
        }

        // The first bytes of data in whole deflate blocks, then a block of the reserved type (RFC 1951 section 3.2.3).
        private static byte[] CorruptGzip(byte[] data, int validBytes)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            {
                gzip.Write(data, 0, validBytes);
                gzip.Flush();
                var valid = output.Length == 0 ? new byte[] { 0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 0xFF } : output.ToArray();
                Array.Resize(ref valid, valid.Length + 16);
                valid.AsSpan(valid.Length - 16).Fill(0xFF);
                return valid;
            }
        }

        // Applies the codings of a Content-Encoding value in order; "deflate" is raw DEFLATE, which the recorder accepts.
        private static byte[] Encode(string codings, byte[] data)
        {
            foreach (var coding in codings.Split(','))
            {
                using var output = new MemoryStream();
                using (Stream encoder = coding.Trim() == "deflate"
                           ? new DeflateStream(output, CompressionMode.Compress, leaveOpen: true)
                           : (Stream)new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
                    encoder.Write(data, 0, data.Length);
                data = output.ToArray();
            }

            return data;
        }
    }
}
