using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using static TurboHTTP.Tests.Testing.RecordReplayRoundTrip;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1872: a form body without a media type is not recorded unredacted, and its match key does not cover the
    /// redacted value. A body that is neither JSON nor a form is stored and compared as before.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayUntypedFormTests
    {
        private const string Secret = "SECRET-VALUE-1872";
        private const string Redacted = "%5BREDACTED%5D";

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

        [TestCase(null, "user=a&password={0}", "user=a&password={0}")]
        [TestCase("", "password={0}", "password={0}")]
        [TestCase("form", "user=a&password={0}&id=7", "user=a&password={0}&id=7")]
        [TestCase(null, "p%61ssword={0}&access+token={0}&flag", "p%61ssword={0}&access+token={0}&flag")]
        [TestCase(null, "x-amz-signature={0}&user=Tom & Jerry", "x-amz-signature={0}&user=Tom & Jerry")]
        public void Form_WithoutAMediaType_IsRedacted(string contentType, string template, string expected)
        {
            var body = Utf8(string.Format(template, Secret));
            _recording.Record((
                Post(body, ("Content-Type", contentType)),
                Response.Of(body, ("Content-Type", contentType), ("Content-Length", body.Length.ToString()))));

            _recording.AssertHoldsNo(Secret);
            var stored = Utf8(string.Format(expected, Redacted));
            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(stored, entry.RequestBody);
            CollectionAssert.AreEqual(stored, entry.ResponseBody);
            Assert.AreEqual(stored.Length.ToString(), entry.ResponseHeader("Content-Length"));
            Assert.AreEqual(_recording.Hmac(stored), entry.RequestBodyHash);

            var other = Utf8(string.Format(template, "another"));
            Assert.IsNull(_recording.Replay(Post(other, ("Content-Type", contentType))).Error);
        }

        [TestCase(null, "a=1&b=2")]
        [TestCase("form", "a=1&b=2")]
        [TestCase(null, "The password=x is wrong")]
        [TestCase(null, "<a href=\"/x?a=1&token=x\">")]
        [TestCase(null, "\u0001&password=x")]
        [TestCase(null, "QUJDRA==")]
        [TestCase("text/plain", "password=x")]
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

        [Test]
        public void CodedForm_WithoutContentType_IsDecodedAndRedacted([Values("gzip", "deflate")] string coding)
        {
            var coded = Encode(coding, Utf8("user=a&password=" + Secret));
            _recording.Record((
                Post(coded, ("Content-Encoding", coding)), Response.Of(coded, ("Content-Encoding", coding))));

            _recording.AssertHoldsNo(Secret);
            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(Utf8("user=a&password=" + Redacted), entry.RequestBody);
            CollectionAssert.AreEqual(Utf8("user=a&password=" + Redacted), entry.ResponseBody);
            Assert.IsNull(entry.ResponseHeader("Content-Encoding"));
        }

        [Test]
        public void CodedForm_WithoutASensitiveField_IsStoredAsReceived()
        {
            var coded = Encode("gzip", Utf8("a=1&b=2"));
            _recording.Record((
                Post(coded, ("Content-Encoding", "gzip")), Response.Of(coded, ("Content-Encoding", "gzip"))));

            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(coded, entry.RequestBody);
            CollectionAssert.AreEqual(coded, entry.ResponseBody);
            Assert.AreEqual(_recording.Hmac(coded), entry.RequestBodyHash);
        }

        // Not UTF-8, so it cannot be redacted: hashing the placeholder would give all such bodies one key.
        [Test]
        public void UnparseableForm_WithoutAMediaType_IsNotCompared()
        {
            var body = Utf8("password=" + Secret + "?");
            body[body.Length - 1] = 0xFF;
            _recording.Record((Post(body), Response.Of(body)));

            _recording.AssertHoldsNo(Secret);
            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(Utf8("[REDACTED]"), entry.RequestBody);
            CollectionAssert.AreEqual(Utf8("[REDACTED]"), entry.ResponseBody);
            Assert.AreEqual("body-not-compared", entry.RequestBodyHash);
        }

        // The sensitive name comes late, and each read returns one byte.
        [Test]
        public void ReplayableStreamForm_WithoutContentType_IsNotCompared()
        {
            var body = Utf8("note=" + new string('x', 5000) + "&p%61ss_word=" + Secret);
            _recording.Record(StreamPost(body));

            Assert.AreEqual("body-not-compared", _recording.ReadEntries()[0].RequestBodyHash);
            StringAssert.DoesNotContain(_recording.Hmac(body), File.ReadAllText(_recording.Path));
            Assert.IsNull(_recording.Replay(StreamPost(body)).Error);
        }

        [TestCase("a=1&b=2")]
        [TestCase("The password=x is wrong")]
        public void ReplayableStreamOther_WithoutContentType_IsStillCompared(string text)
        {
            AssertStreamBodyIsCompared(text);
        }

        // Not a [TestCase] argument: an IL2CPP player drops a NUL at the end of an attribute string. A literal in a
        // method body keeps it (#1514, #1906).
        [Test]
        public void ReplayableStreamWithTrailingNul_WithoutContentType_IsStillCompared()
        {
            AssertStreamBodyIsCompared("password=x" + (char)0);
        }

        private void AssertStreamBodyIsCompared(string text)
        {
            _recording.Record(StreamPost(Utf8(text)));

            Assert.AreEqual(_recording.Hmac(Utf8(text)), _recording.ReadEntries()[0].RequestBodyHash);
            Assert.IsNull(_recording.Replay(StreamPost(Utf8(text))).Error);
            Assert.IsNotNull(_recording.Replay(StreamPost(Utf8(text + "+"))).Error);
        }

        // Names of a form are sensitive by either list, so a policy without JSON names still redacts one.
        [Test]
        public void PolicyWithQueryNamesOnly_RedactsTheForm_AndKeepsJson()
        {
            var policy = new RecordReplayRedactionPolicy(null, new[] { "pin" }, Array.Empty<string>());
            var json = "{\"q\":\"a=1&pin=1234\"}";
            using (var transport = new RecordReplayTransport(
                       new MockTransport(),
                       new RecordReplayTransportOptions
                       {
                           Mode = RecordReplayMode.Record,
                           RecordingPath = _recording.Path,
                           AutoFlushOnDispose = false,
                           RedactionPolicy = policy
                       }))
            {
                Dispatch(transport, Post(Utf8("a=1&pin=1234")));
                Dispatch(transport, Post(Utf8(json)));
                transport.SaveRecordings();
            }

            var entries = _recording.ReadEntries();
            CollectionAssert.AreEqual(Utf8("a=1&pin=" + Redacted), entries[0].RequestBody);
            CollectionAssert.AreEqual(Utf8(json), entries[1].RequestBody);
        }

        // A version-1 key hashes the raw body. It still matches, and a mismatch message does not show the hash.
        [Test]
        public void Version1Recording_StillReplays_AndItsHashIsNotShown()
        {
            var body = "user=a&password=1234";
            _recording.Record(Post(Utf8(body)));
            var hash = _recording.ReadEntries()[0].RequestBodyHash;
            var salt = (string)_recording.ReadRoot()["KeySalt"];
            _recording.RewriteFile(text => text
                .Replace(hash, "sha256:" + Sha256(body))
                .Replace("\"KeySalt\":\"" + salt + "\"", "\"KeySalt\":null")
                .Replace("\"Version\":2", "\"Version\":1"));
            StringAssert.Contains("\"Version\":1", File.ReadAllText(_recording.Path));

            Assert.AreEqual("ok", _recording.Replay(Post(Utf8(body))).Body);
            var miss = _recording.Replay(Post(Utf8(body + "5"))).Error;
            StringAssert.Contains("|[REDACTED]'", miss);
            StringAssert.DoesNotContain(Sha256(body + "5"), miss);
        }

        private static string Sha256(string text)
        {
            using var sha = SHA256.Create();
            return Hex(sha.ComputeHash(Utf8(text)));
        }

        private static UHttpRequest StreamPost(byte[] body)
        {
            return Post(null).WithBodyFactory(_ => new ValueTask<Stream>(new OneByteStream(body)));
        }

        private sealed class OneByteStream : MemoryStream
        {
            internal OneByteStream(byte[] data)
                : base(data, writable: false)
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

            public override ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                System.Threading.CancellationToken cancellationToken = default)
            {
                return new ValueTask<int>(base.Read(buffer.Span.Slice(0, Math.Min(buffer.Length, 1))));
            }
        }
    }
}
