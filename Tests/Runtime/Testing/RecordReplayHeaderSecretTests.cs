using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using static TurboHTTP.Tests.Testing.RecordReplayRoundTrip;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1860: neither a match header nor a digest header carries a secret into the recording, a mismatch message or a
    /// log line. Recordings whose keys hold raw header values (schema version 1, or no KeySalt) still replay.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayHeaderSecretTests
    {
        private const string Secret = "SECRET-VALUE-1860";
        private const string OldSecret = "OLD-VALUE-1860";
        private const string JsonType = "application/json";

        private static readonly string[] DigestNames = { "Content-Digest", "Repr-Digest", "Digest", "Content-MD5" };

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
        public void UrlValuedMatchHeader_IsRedactedInKeyAndMessage([Values] RecordReplayMismatchPolicy policy)
        {
            _recording.MatchHeaderNames = new[] { "Referer" };
            _recording.MismatchPolicy = policy;
            _recording.Record(WithReferer(Secret, 1));

            _recording.AssertHoldsNo(Secret);
            StringAssert.Contains("access_token=[REDACTED]", _recording.ReadEntries()[0].RequestKey);
            Assert.AreEqual("ok", _recording.Replay(WithReferer(Secret, 1)).Body);
            Assert.AreEqual("ok", _recording.Replay(WithReferer("rotated", 1)).Body);

            // Another path, so that Relaxed finds no entry either.
            var miss = WithReferer(Secret, 2, "/other");
            AssertMissWithoutSecret(miss, "page=2");
        }

        [Test]
        public void SensitiveMatchHeader_WithoutKeySalt_StillReplays_AndIsNotShown(
            [Values] RecordReplayMismatchPolicy policy,
            [Values(1, 2)] int version)
        {
            _recording.MatchHeaderNames = new[] { "Authorization" };
            _recording.MismatchPolicy = policy;
            _recording.Record(WithAuthorization(OldSecret, RecordReplayRoundTrip.Url));
            MakeOld(version, dropSalt: true);
            _recording.RewriteFile(text => Regex.Replace(text, "hmac-sha256:[0-9a-f]{64}", "Bearer " + OldSecret));
            StringAssert.Contains("authorization=Bearer " + OldSecret, _recording.ReadEntries()[0].RequestKey);

            Assert.AreEqual("ok", _recording.Replay(WithAuthorization(OldSecret, RecordReplayRoundTrip.Url)).Body);
            AssertMissWithoutSecret(
                WithAuthorization(Secret, "https://roundtrip.example.test/other"), "authorization=[REDACTED]");
        }

        [Test]
        public void Version1UrlValuedMatchHeader_StillReplays_AndIsNotShown()
        {
            _recording.MatchHeaderNames = new[] { "Referer" };
            _recording.Record(WithReferer(OldSecret, 1));
            MakeOld(version: 1, dropSalt: false);
            var key = _recording.ReadEntries()[0].RequestKey;
            var rawKey = key.Replace("[REDACTED]", OldSecret).Replace("page=1", "page=1#" + OldSecret);
            _recording.RewriteFile(text => text.Replace(key, rawKey));
            StringAssert.Contains("access_token=" + OldSecret, _recording.ReadEntries()[0].RequestKey);

            Assert.AreEqual("ok", _recording.Replay(WithReferer(OldSecret, 1)).Body);
            AssertMissWithoutSecret(WithReferer(Secret, 1), "access_token=[REDACTED]");
        }

        // A version-1 key hashes the raw body; without a salt, a short password could be guessed from it in a log.
        [TestCase(JsonType, "{\"password\":\"1234\"}")]
        [TestCase(null, "{\"password\":\"1234\"}")]
        public void Version1BodyHash_StillMatches_AndIsNotShown(string contentType, string body)
        {
            _recording.Record(Post(Utf8(body), ("Content-Type", contentType)));
            var hash = _recording.ReadEntries()[0].RequestBodyHash;
            MakeOld(version: 1, dropSalt: true);
            _recording.RewriteFile(text => text.Replace(hash, "sha256:" + Sha256(body)));

            Assert.AreEqual("ok", _recording.Replay(Post(Utf8(body), ("Content-Type", contentType))).Body);
            var miss = _recording.Replay(Post(Utf8(body + " "), ("Content-Type", contentType)));
            StringAssert.Contains("|[REDACTED]'", miss.Error);
            StringAssert.DoesNotContain(Sha256(body + " "), miss.Error);
        }

        [Test]
        public void Digests_OfARedactedBody_AreDropped()
        {
            var body = Utf8("{\"id\":1,\"access_token\":\"" + Secret + "\"}");
            _recording.MatchHeaderNames = DigestNames;
            _recording.Record((WithDigests(body, JsonType), DigestResponse(body, JsonType)));

            var entry = _recording.ReadEntries()[0];
            AssertDigests(entry, stored: false);
            StringAssert.DoesNotContain("digest", entry.RequestKey);

            var replayed = _recording.Replay(WithDigests(body, JsonType));
            Assert.IsNull(replayed.Error);
            Assert.IsNull(replayed.Headers.Get("Content-Digest"));

            var miss = _recording.Replay(WithDigests(Utf8("{\"id\":2,\"access_token\":\"" + Secret + "\"}"), JsonType));
            StringAssert.DoesNotContain("digest", miss.Error);
        }

        [TestCase(JsonType, "{\"id\":1}")]
        [TestCase("image/png", "{\"access_token\":\"x\"}")]
        public void Digests_OfAnUnchangedBody_AreStoredAndMatched(string contentType, string text)
        {
            _recording.MatchHeaderNames = DigestNames;
            _recording.Record((WithDigests(Utf8(text), contentType), DigestResponse(Utf8(text), contentType)));

            var entry = _recording.ReadEntries()[0];
            AssertDigests(entry, stored: true);
            StringAssert.Contains("content-digest=" + Digest(Utf8(text)), entry.RequestKey);
            Assert.AreEqual(Digest(Utf8(text)), _recording.Replay(WithDigests(Utf8(text), contentType)).Headers.Get("Content-Digest"));
        }

        // The digests cover the coded bytes, and the body is stored decoded: a client that checks them would fail.
        [Test]
        public void Digests_OfADecodedBody_AreDropped()
        {
            var body = Encode("gzip", Utf8("{\"id\":1}"));
            var response = DigestResponse(body, JsonType);
            response.Headers.Set("Content-Encoding", "gzip");

            _recording.Record((Post(null), response));

            Assert.IsNull(_recording.ReadEntries()[0].ResponseHeader("Content-Digest"));
        }

        // Nobody has read these bodies, so nobody knows whether redaction would have changed them.
        [Test]
        public void Digests_OfAnUnreadBody_AreDropped_UnlessItsTypeIsNotRedacted()
        {
            var body = Utf8("{\"access_token\":\"" + Secret + "\"}");
            var failed = DigestResponse(body, JsonType);
            failed.Fails = true;
            _recording.Record(
                (WithDigests(body, JsonType).WithBodyFactory(_ => Open(body)), failed),
                (WithDigests(body, null).WithBodyFactory(_ => Open(body)), Response.Text("ok")),
                (WithDigests(body, "image/png").WithBodyFactory(_ => Open(body)), Response.Text("ok")));

            var entries = _recording.ReadEntries();
            AssertDigests(entries[0], stored: false);
            Assert.IsNull(entries[1].RequestHeader("Content-Digest"));
            Assert.AreEqual(Digest(body), entries[2].RequestHeader("Content-Digest"));
        }

        private void AssertMissWithoutSecret(UHttpRequest request, string expected)
        {
            _recording.Logs.Clear();
            var miss = _recording.Replay(request);

            Assert.IsNotNull(miss.Error);
            StringAssert.Contains(expected, miss.Error);
            StringAssert.DoesNotContain(Secret, miss.Error);
            StringAssert.DoesNotContain(Secret, string.Join("\n", _recording.Logs));
            if (_recording.MismatchPolicy != RecordReplayMismatchPolicy.Strict)
                Assert.That(_recording.Logs, Has.Some.Contains(expected));
        }

        private void AssertDigests(Entry entry, bool stored)
        {
            foreach (var name in DigestNames)
            {
                Assert.AreEqual(stored, entry.RequestHeader(name) != null, "request " + name);
                Assert.AreEqual(stored, entry.ResponseHeader(name) != null, "response " + name);
            }
        }

        private void MakeOld(int version, bool dropSalt)
        {
            _recording.RewriteFile(text =>
            {
                text = Regex.Replace(text, "\"Version\"\\s*:\\s*2", "\"Version\":" + version);
                return dropSalt ? Regex.Replace(text, "\"KeySalt\"\\s*:\\s*\"[^\"]*\"", "\"KeySalt\":null") : text;
            });
        }

        private static ValueTask<Stream> Open(byte[] body) => new ValueTask<Stream>(new MemoryStream(body, writable: false));

        private static UHttpRequest WithReferer(string token, int page, string path = "")
        {
            var headers = new HttpHeaders();
            headers.Set("Referer", "https://app.example.test/cb?access_token=" + token + "&page=" + page + "#" + token);
            return new UHttpRequest(HttpMethod.GET, new Uri(RecordReplayRoundTrip.Url + path), headers);
        }

        private static UHttpRequest WithAuthorization(string token, string url)
        {
            var headers = new HttpHeaders();
            headers.Set("Authorization", "Bearer " + token);
            return new UHttpRequest(HttpMethod.GET, new Uri(url), headers);
        }

        private static UHttpRequest WithDigests(byte[] body, string contentType)
        {
            var request = Post(body, ("Content-Type", contentType));
            foreach (var name in DigestNames)
                request.Headers.Set(name, Digest(body));
            return request;
        }

        private static Response DigestResponse(byte[] body, string contentType)
        {
            var response = Response.Of(body, ("Content-Type", contentType));
            foreach (var name in DigestNames)
                response.Headers.Set(name, Digest(body));
            return response;
        }

        private static string Digest(byte[] body)
        {
            using var sha = SHA256.Create();
            return "sha-256=:" + Convert.ToBase64String(sha.ComputeHash(body)) + ":";
        }

        private static string Sha256(string body)
        {
            using var sha = SHA256.Create();
            return Hex(sha.ComputeHash(Utf8(body)));
        }
    }
}
