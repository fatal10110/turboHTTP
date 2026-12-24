#if NETCOREAPP
using System;
#endif
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using static TurboHTTP.Tests.Testing.RecordReplayRoundTrip;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1861: a content-coded JSON or form request body is decoded, on record and on replay, before it is redacted and
    /// hashed, so different bodies get different keys. One that cannot be decoded is marked as not compared.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayCodedRequestTests
    {
        private const string Secret = "SECRET-VALUE-1861";
        private const string JsonType = "application/json";
        private const string FormType = "application/x-www-form-urlencoded";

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

        [Test]
        public void DifferentCodedBodies_ReplayTheirOwnResponse_InAnyOrder(
            [Values("gzip", "deflate", "deflate, x-gzip")] string coding,
            [Values(JsonType, FormType)] string contentType)
        {
            _recording.Record(
                (Coded(coding, contentType, Body(contentType, 1, Secret)), Response.Text("first")),
                (Coded(coding, contentType, Body(contentType, 2, Secret)), Response.Text("second")));

            var entries = _recording.ReadEntries();
            Assert.AreNotEqual(entries[0].RequestKey, entries[1].RequestKey);
            _recording.AssertHoldsNo(Secret);
            Assert.AreEqual(coding, entries[0].RequestHeader("Content-Encoding"), "request headers are stored as sent");

            using var replay = _recording.OpenReplay();
            Assert.AreEqual("second", Dispatch(replay, Coded(coding, contentType, Body(contentType, 2, Secret))).Body);
            Assert.AreEqual("first", Dispatch(replay, Coded(coding, contentType, Body(contentType, 1, Secret))).Body);
            Assert.IsNotNull(_recording.Replay(Coded(coding, contentType, Body(contentType, 3, Secret))).Error);
            Assert.IsEmpty(_recording.Logs, "both bodies are compared");
        }

        [Test]
        public void CodedBodies_ThatDifferInARedactedField_ShareAKey([Values(JsonType, FormType)] string contentType)
        {
            _recording.Record(
                (Coded("gzip", contentType, Body(contentType, 1, Secret)), Response.Text("first")),
                (Coded("gzip", contentType, Body(contentType, 1, "other-secret")), Response.Text("second")));

            var entries = _recording.ReadEntries();
            Assert.AreEqual(entries[0].RequestKey, entries[1].RequestKey);
            CollectionAssert.AreEqual(entries[0].RequestBody, entries[1].RequestBody);
            _recording.AssertHoldsNo(Secret);
            _recording.AssertHoldsNo("other-secret");
            Assert.AreEqual("first", _recording.Replay(Coded("gzip", contentType, Body(contentType, 1, "third"))).Body);
        }

        // 32 MB of JSON in about 32 KB: decoding stops at MaxRecordBytes, on record and on replay.
        [Test]
        public void DecompressionBomb_IsBoundedByMaxRecordBytes_AndNotCompared()
        {
            _recording.MaxRecordBytes = 64 * 1024;
            var bomb = Encode("gzip", Utf8("{\"access_token\":\"" + Secret + "\",\"a\":\"" + new string('a', 32 * 1024 * 1024) + "\"}"));

            _recording.Record((Json("gzip", bomb), Response.Text("ok")));
#if NETCOREAPP
            // Measured the second time, on .NET only: Unity has no process-wide exact counter.
            var before = GC.GetTotalAllocatedBytes(precise: true);
            _recording.Record((Json("gzip", bomb), Response.Text("ok")));
            Assert.Less(GC.GetTotalAllocatedBytes(precise: true) - before, 4 * 1024 * 1024, "decoding stops at the limit");
#endif
            AssertNotCompared(bomb, "gzip", "MaxRecordBytes");
        }

        [Test]
        public void DecodedBody_ExactlyMaxRecordBytes_IsCompared()
        {
            var body = Body(JsonType, 1, Secret);
            _recording.MaxRecordBytes = body.Length;

            _recording.Record(Coded("gzip", JsonType, body));

            StringAssert.StartsWith("hmac-sha256:", _recording.ReadEntries()[0].RequestBodyHash);
        }

        [Test]
        public void UnsupportedCoding_IsNotCompared()
        {
            var body = Body(JsonType, 1, Secret);
            _recording.Record(Json("br", body));

            AssertNotCompared(body, "br", "Content-Encoding 'br' cannot be decoded");
        }

        [Test]
        public void CorruptCoding_IsNotCompared()
        {
            var body = Body(JsonType, 1, Secret);
            _recording.Record(Json("gzip", body));

            AssertNotCompared(body, "gzip", "the gzip body could not be decoded");
        }

        // Decoded, but not JSON: the reason differs from a coding that fails, the outcome does not.
        [Test]
        public void DecodedBody_ThatCannotBeParsed_IsNotCompared()
        {
            var body = Encode("gzip", Utf8("{\"access_token\":\"" + Secret + "\""));
            _recording.Record(Json("gzip", body));

            AssertNotCompared(body, "gzip", "JSON body could not be parsed");
        }

        // Version-2 recordings match an uncoded, typed body like this on the hash of the placeholder.
        [Test]
        public void UncodedTypedBody_ThatCannotBeParsed_IsComparedAsThePlaceholder()
        {
            _recording.Record(Post(Utf8("{\"access_token\":\"" + Secret + "\""), ("Content-Type", JsonType)));

            Assert.AreEqual(_recording.Hmac(Utf8("[REDACTED]")), _recording.ReadEntries()[0].RequestBodyHash);
            _recording.AssertHoldsNo(Secret);
        }

        // The body is not parsed, so its coding does not matter: stored and hashed as sent, as before.
        [Test]
        public void CodedBody_OfAnotherType_IsStoredAsSent([Values("gzip", "br")] string coding)
        {
            var body = Encode("gzip", Utf8("image"));
            _recording.Record(Post(body, ("Content-Type", "image/png"), ("Content-Encoding", coding)));

            var entry = _recording.ReadEntries()[0];
            CollectionAssert.AreEqual(body, entry.RequestBody);
            Assert.AreEqual(_recording.Hmac(body), entry.RequestBodyHash);
            Assert.IsEmpty(_recording.Logs);
        }

        private void AssertNotCompared(byte[] body, string coding, string reason)
        {
            var entry = _recording.ReadEntries()[0];
            Assert.AreEqual("body-not-compared", entry.RequestBodyHash);
            StringAssert.EndsWith("|body-not-compared", entry.RequestKey);
            Assert.AreEqual("[REDACTED]", Encoding.UTF8.GetString(entry.RequestBody));
            _recording.AssertHoldsNo(Secret);
            Assert.That(_recording.Logs, Has.Some.Contains(reason));
            Assert.That(_recording.Logs, Has.Some.Contains("is not part of the match key"));

            _recording.Logs.Clear();
            Assert.AreEqual("ok", _recording.Replay(Json(coding, body)).Body);
            var miss = Json(coding, body);
            miss.Headers.Set("Accept", "text/plain");
            StringAssert.Contains("The request body was not compared", _recording.Replay(miss).Error);
            _recording.AssertHoldsNo(Secret);
        }

        private static UHttpRequest Coded(string coding, string contentType, byte[] body)
        {
            return Post(Encode(coding, body), ("Content-Type", contentType), ("Content-Encoding", coding));
        }

        private static UHttpRequest Json(string coding, byte[] sent)
        {
            return Post(sent, ("Content-Type", JsonType), ("Content-Encoding", coding));
        }

        private static byte[] Body(string contentType, int id, string secret)
        {
            return Utf8(contentType == JsonType
                ? "{\"id\":" + id + ",\"access_token\":\"" + secret + "\"}"
                : "id=" + id + "&access_token=" + secret);
        }
    }
}
