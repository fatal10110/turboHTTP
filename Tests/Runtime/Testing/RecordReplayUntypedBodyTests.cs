using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;
using static TurboHTTP.Tests.Testing.RecordReplayRoundTrip;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1859: a JSON body whose Content-Type is missing, unusable or names several media types is not recorded
    /// unredacted, and its match key does not cover the redacted value. Other bodies are stored as before.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayUntypedBodyTests
    {
        private const string Secret = "SECRET-VALUE-1859";
        private const string Placeholder = "[REDACTED]";

        private RecordReplayRoundTrip _recording;

        [SetUp]
        public void SetUp()
        {
            _recording = new RecordReplayRoundTrip();
        }

        [TearDown]
        public void TearDown()
        {
            _recording.Dispose();
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("json")]
        public void JsonBody_WithoutAMediaType_IsRedactedAsJson(string contentType)
        {
            foreach (var prefix in new[] { "", " \r\n\t", "\uFEFF", "\uFEFF " })
            {
                var json = Utf8(prefix + Json(Secret));
                _recording.Record((
                    Post(json, ("Content-Type", contentType)),
                    Response.Of(json, ("Content-Type", contentType), ("Content-Length", json.Length.ToString()))));

                _recording.AssertHoldsNo(Secret);
                var entry = _recording.ReadEntries()[0];
                StringAssert.Contains("\"id\":7", Encoding.UTF8.GetString(entry.RequestBody));
                StringAssert.Contains("\"id\":7", Encoding.UTF8.GetString(entry.ResponseBody));
                Assert.AreEqual(entry.ResponseBody.Length.ToString(), entry.ResponseHeader("Content-Length"));
                Assert.AreNotEqual(_recording.Hmac(json), entry.RequestBodyHash);

                var other = Utf8(prefix + Json("another"));
                Assert.IsNull(_recording.Replay(Post(other, ("Content-Type", contentType))).Error);
            }
        }

        [TestCase("application/json, application/json")]
        [TestCase("application/json; charset=utf-8, text/plain")]
        [TestCase("text/plain", "application/json")]
        [TestCase("image/png,application/x-www-form-urlencoded")]
        public void SeveralMediaTypes_OneRedactable_FailClosed(params string[] contentTypes)
        {
            var json = Utf8(Json(Secret));
            var headers = new (string, string)[contentTypes.Length];
            for (int i = 0; i < headers.Length; i++)
                headers[i] = ("Content-Type", contentTypes[i]);

            _recording.Record((Post(json, headers), Response.Of(json, headers)));

            _recording.AssertHoldsNo(Secret);
            var entry = _recording.ReadEntries()[0];
            Assert.AreEqual(Placeholder, Encoding.UTF8.GetString(entry.RequestBody));
            Assert.AreEqual(Placeholder, Encoding.UTF8.GetString(entry.ResponseBody));
            Assert.AreEqual("body-not-compared", entry.RequestBodyHash);
            Assert.That(_recording.Logs, Has.Some.Contains("body-not-compared"));
            Assert.IsNull(_recording.Replay(Post(json, headers)).Error);
        }

        [TestCase("image/png", "{\"access_token\":\"x\"}")]
        [TestCase("text/plain", "{\"access_token\":\"x\"}")]
        [TestCase("image/png, text/plain", "{\"access_token\":\"x\"}")]
        [TestCase(null, "plain text {}")]
        [TestCase(null, "\u0001\u0002\u0003{")]
        [TestCase(null, " \r\n")]
        [TestCase("json", "plain text")]
        public void OtherBody_IsStoredAndComparedByteForByte(string contentType, string text)
        {
            var body = Utf8(text);
            _recording.Record((Post(body, ("Content-Type", contentType)), Response.Of(body, ("Content-Type", contentType))));

            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(body, entry.RequestBody);
            CollectionAssert.AreEqual(body, entry.ResponseBody);
            Assert.AreEqual(_recording.Hmac(body), entry.RequestBodyHash);
            Assert.IsEmpty(_recording.Logs);
        }

        // The placeholder of a body that only looks like JSON is not hashed: all such bodies would share a key, and
        // replay would answer one with the response of another without a word.
        [Test]
        public void UnparseableJsonShape_WithoutAMediaType_IsNotCompared(
            [Values(null, "json")] string contentType,
            [Values(null, "gzip", "deflate")] string coding)
        {
            _recording.Record(
                (UnparseablePost("first", contentType, coding), Response.Text("first")),
                (UnparseablePost("second", contentType, coding), Response.Text("second")));

            _recording.AssertHoldsNo(Secret);
            foreach (var entry in _recording.ReadEntries())
            {
                Assert.AreEqual(Placeholder, Encoding.UTF8.GetString(entry.RequestBody));
                Assert.AreEqual("body-not-compared", entry.RequestBodyHash);
                StringAssert.EndsWith("|body-not-compared", entry.RequestKey);
            }

            Assert.That(_recording.Logs, Has.Some.Contains("JSON body could not be parsed"));
            Assert.That(_recording.Logs, Has.Some.Contains("cannot be parsed and has a content coding or no media type"));

            var miss = UnparseablePost("first", contentType, coding);
            miss.Headers.Set("Accept", "text/plain");
            StringAssert.Contains(
                "cannot be parsed and has a content coding or no media type", _recording.Replay(miss).Error);
            _recording.AssertHoldsNo(Secret);
        }

        // The start of a byte order mark is not one, and no JSON starts with it.
        [Test]
        public void CutByteOrderMark_IsNotTakenForJson([Values(1, 2)] int bomBytes)
        {
            var body = new byte[] { 0xEF, 0xBB, (byte)'{', (byte)'}' };
            if (bomBytes == 1)
                body = new byte[] { 0xEF, (byte)'{', (byte)'}' };

            _recording.Record(Post(body));

            CollectionAssert.AreEqual(body, _recording.ReadEntries()[0].RequestBody);
        }

        [Test]
        public void CodedJson_WithoutContentType_IsDecodedAndRedacted([Values("gzip", "deflate")] string coding)
        {
            var coded = Encode(coding, Utf8(Json(Secret)));
            _recording.Record((
                Post(coded, ("Content-Encoding", coding)),
                Response.Of(coded, ("Content-Encoding", coding), ("Content-Length", coded.Length.ToString()))));

            _recording.AssertHoldsNo(Secret);
            var entry = _recording.ReadEntries()[0];
            StringAssert.Contains(Placeholder, Encoding.UTF8.GetString(entry.RequestBody));
            StringAssert.Contains(Placeholder, Encoding.UTF8.GetString(entry.ResponseBody));
            Assert.IsNull(entry.ResponseHeader("Content-Encoding"));
            Assert.AreNotEqual(_recording.Hmac(coded), entry.RequestBodyHash);
        }

        [Test]
        public void CodedText_WithoutContentType_IsStoredAsReceived()
        {
            var coded = Encode("gzip", Utf8("plain text"));
            _recording.Record((
                Post(coded, ("Content-Encoding", "gzip")), Response.Of(coded, ("Content-Encoding", "gzip"))));

            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(coded, entry.RequestBody);
            CollectionAssert.AreEqual(coded, entry.ResponseBody);
            Assert.AreEqual("gzip", entry.ResponseHeader("Content-Encoding"));
            Assert.AreEqual(_recording.Hmac(coded), entry.RequestBodyHash);
        }

        [Test]
        public void UndecodableResponse_WithoutContentType_FailsTheRecording()
        {
            var ex = Assert.Throws<InvalidOperationException>(() => _recording.Record((
                Post(null), Response.Of(Utf8("\u0001" + Secret), ("Content-Encoding", "br")))));

            StringAssert.Contains("Content-Encoding 'br'", ex.Message);
            StringAssert.DoesNotContain(Secret, ex.Message);
            Assert.IsFalse(File.Exists(_recording.Path));
        }

        // A stream-backed JSON body is not hashed: the hash key is in the file, so it would cover the secret.
        [TestCase("", null)]
        [TestCase("\uFEFF \n", null)]
        [TestCase("", "gzip")]
        public void ReplayableStreamJson_WithoutContentType_IsNotCompared(string prefix, string coding)
        {
            var body = Utf8(prefix + Json(Secret));
            if (coding != null)
                body = Encode(coding, body);

            _recording.Record(StreamPost(body, coding));

            var entry = _recording.ReadEntries()[0];
            Assert.AreEqual("body-not-compared", entry.RequestBodyHash);
            StringAssert.DoesNotContain(_recording.Hmac(body), File.ReadAllText(_recording.Path));
            Assert.IsNull(_recording.Replay(StreamPost(body, coding)).Error);
        }

        [Test]
        public void ReplayableStreamText_WithoutContentType_IsStillCompared()
        {
            _recording.Record(StreamPost(Utf8("plain text"), null));

            Assert.AreEqual(_recording.Hmac(Utf8("plain text")), _recording.ReadEntries()[0].RequestBodyHash);
            Assert.IsNull(_recording.Replay(StreamPost(Utf8("plain text"), null)).Error);
            Assert.IsNotNull(_recording.Replay(StreamPost(Utf8("other text"), null)).Error);
        }

        // The recorder cannot reference the monitor, so this pins that both hide the same uncoded bodies.
        [Test]
        public void RecorderAndMonitor_HideTheSameBodies()
        {
            var contentTypes = new[]
            {
                null, "", "application/json", "text/json", "application/problem+json; charset=utf-8", "text/plain",
                "image/png", "application/x-www-form-urlencoded", "application/json, application/json",
                "text/plain, application/json", "image/png, text/plain", "multipart/form-data",
                "multipart/form-data; boundary=a, text/plain"
            };
            var bodies = new[]
            {
                Json(Secret), "\uFEFF [" + Json(Secret) + "]", "{\"a\":1}", "[not json", "plain", "password=" + Secret, "a=1"
            };

            foreach (var contentType in contentTypes)
            {
                foreach (var text in bodies)
                {
                    var body = Utf8(text);
                    var headers = new Dictionary<string, string>();
                    if (contentType != null)
                        headers["Content-Type"] = contentType;
                    var expected = MonitorBodyRedaction.TryRedact(body, headers, false, int.MaxValue, out var redacted)
                        ? redacted
                        : body;

                    _recording.Record((
                        Post(body, ("Content-Type", contentType)), Response.Of(body, ("Content-Type", contentType))));

                    var entry = _recording.ReadEntries()[0];
                    var label = (contentType ?? "(none)") + " / " + text;
                    Assert.AreEqual(Hidden(expected), Hidden(entry.RequestBody), label);
                    Assert.AreEqual(Hidden(expected), Hidden(entry.ResponseBody), label);
                }
            }
        }

        // 0: kept, 1: redacted in place, 2: replaced whole.
        private static int Hidden(byte[] body)
        {
            var text = Encoding.UTF8.GetString(body);
            return text == Placeholder ? 2 : text.Contains("REDACTED") ? 1 : 0;
        }

        private static string Json(string secret) => "{\"id\":7,\"access_token\":\"" + secret + "\"}";

        private static UHttpRequest UnparseablePost(string id, string contentType, string coding)
        {
            var body = Utf8("[INFO] " + id + " " + Secret);
            return Post(
                coding == null ? body : Encode(coding, body),
                ("Content-Type", contentType),
                ("Content-Encoding", coding));
        }

        // One byte per read, so that the JSON probe crosses read boundaries.
        private static UHttpRequest StreamPost(byte[] body, string coding)
        {
            return Post(null, ("Content-Encoding", coding))
                .WithBodyFactory(_ => new ValueTask<Stream>(new OneByteStream(body)));
        }

        private sealed class OneByteStream : MemoryStream
        {
            internal OneByteStream(byte[] data)
                : base(data, writable: false)
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

            public override int Read(Span<byte> buffer) => base.Read(buffer.Slice(0, Math.Min(buffer.Length, 1)));

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                System.Threading.CancellationToken cancellationToken = default)
            {
                return new ValueTask<int>(Read(buffer.Span));
            }
        }
    }
}
