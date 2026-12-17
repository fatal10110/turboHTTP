using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Record/replay match keys and what a recording holds: the whole request body is hashed (#1077, #1080),
    /// a caller-cancelled request is not recorded (#1086), key-less query components and URL fragments are
    /// redacted (#1404), and the redaction policy is copied at construction (#1083).
    /// </summary>
    [TestFixture]
    public class RecordReplayKeyTests
    {
        private const int TwoMiB = 2 * 1024 * 1024;

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-key-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        // #1077, #1080: two 2 MiB bodies that differ only in the middle no longer share a key, and the key holds
        // the HMAC-SHA256 of the whole body, as its prefix says.
        [Test]
        public void LargeBufferedBodies_DifferingOnlyMidBody_DoNotMatch()
        {
            var recorded = Pattern(TwoMiB);
            var changed = (byte[])recorded.Clone();
            changed[TwoMiB / 2] ^= 0xFF;

            Record(Upload(recorded));

            var text = File.ReadAllText(_path);
            var salt = Convert.FromBase64String(Regex.Match(text, "\"KeySalt\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value);
            using (var hmac = new HMACSHA256(salt))
            {
                var expected = "hmac-sha256:" + ToHex(hmac.ComputeHash(recorded));
                StringAssert.Contains("\"RequestBodyHash\":\"" + expected + "\"", text.Replace(" ", string.Empty));
            }

            using var replay = ReplayTransport();
            var miss = Dispatch(replay, Upload(changed));
            Assert.IsNotNull(miss.Error, "a body changed mid-way must not match the recording");
            StringAssert.Contains("No replay recording matched", miss.Error.Message);

            var hit = Dispatch(replay, Upload(recorded));
            Assert.IsNull(hit.Error);
            Assert.AreEqual("uploaded", hit.Body);
        }

        // #1080: a replayable stream-backed body (like a file body) is hashed at record and replay time.
        [Test]
        public void ReplayableStreamBodies_WithDifferentContent_DoNotMatch()
        {
            var recorded = Pattern(300 * 1024);
            var changed = (byte[])recorded.Clone();
            changed[150 * 1024] ^= 0x01;

            Record(StreamUpload(new MemoryStream(recorded)));
            Assert.That(File.ReadAllText(_path), Does.Not.Contain("sha256:empty"));

            using var replay = ReplayTransport();
            var miss = Dispatch(replay, StreamUpload(new MemoryStream(changed)));
            Assert.IsNotNull(miss.Error, "a different stream body must not match the recording");
            StringAssert.Contains("No replay recording matched", miss.Error.Message);

            var hit = Dispatch(replay, StreamUpload(new MemoryStream(recorded)));
            Assert.IsNull(hit.Error);
            Assert.AreEqual("uploaded", hit.Body);
        }

        // #1080: two uploads of different files (WithFileBody) to the same URL no longer share a key.
        [Test]
        public void FileBodies_WithDifferentContent_DoNotMatch()
        {
            var recordedFile = _path + ".a.bin";
            var changedFile = _path + ".b.bin";
            var recorded = Pattern(200 * 1024);
            var changed = (byte[])recorded.Clone();
            changed[100 * 1024] ^= 0x80;
            File.WriteAllBytes(recordedFile, recorded);
            File.WriteAllBytes(changedFile, changed);
            try
            {
                Record(Upload(null).WithFileBody(recordedFile));

                using var replay = ReplayTransport();
                var miss = Dispatch(replay, Upload(null).WithFileBody(changedFile));
                Assert.IsNotNull(miss.Error, "a different file must not match the recording");
                StringAssert.Contains("No replay recording matched", miss.Error.Message);

                var hit = Dispatch(replay, Upload(null).WithFileBody(recordedFile));
                Assert.IsNull(hit.Error);
                Assert.AreEqual("uploaded", hit.Body);
            }
            finally
            {
                File.Delete(recordedFile);
                File.Delete(changedFile);
            }
        }

        // #1080: a body factory is hashed through its own read session, so the inner transport still gets a
        // fresh stream, and the key equals the key of the same bytes in a seekable stream.
        [Test]
        public void FactoryBody_IsHashedLikeTheSameStreamBody()
        {
            var payload = Pattern(70 * 1024);
            var opened = 0;
            var request = Upload(null).WithBodyFactory(_ =>
            {
                Interlocked.Increment(ref opened);
                return new ValueTask<Stream>(new MemoryStream(payload));
            });

            Record(request);
            // One session is the recorder's hash before the send; the other is the inner MockTransport, which
            // reads the factory body through its own fresh session to capture it (#1241).
            Assert.AreEqual(2, Volatile.Read(ref opened),
                "the recorder hashes the body in one session and the inner transport reads a fresh one");

            using var replay = ReplayTransport();
            var hit = Dispatch(replay, StreamUpload(new MemoryStream(payload)));
            Assert.IsNull(hit.Error);
        }

        // #1080: a non-replayable stream is not read; the key says so, and so do the log and the mismatch message.
        [Test]
        public void NonReplayableStreamBody_IsMarkedBodyNotCompared()
        {
            var logs = new List<string>();
            Record(logs, StreamUpload(new NonSeekableStream(Pattern(1024))));

            Assert.That(File.ReadAllText(_path), Does.Contain("body-not-compared"));
            Assert.That(logs, Has.Some.Contains("body-not-compared"));

            using var replay = ReplayTransport();
            var other = StreamUpload(new NonSeekableStream(Pattern(10)));
            other.Headers.Set("Accept", "text/plain");
            var miss = Dispatch(replay, other);
            Assert.IsNotNull(miss.Error);
            StringAssert.Contains("body-not-compared", miss.Error.Message);
        }

        // #1404: a key-less query component (a pre-signed token) and URL fragments never reach the file, and
        // the request still replays.
        [Test]
        public void KeylessQueryComponentsAndFragments_AreRedacted_AndStillReplay()
        {
            const string url = "https://cdn.example.test/file?SIGNED-TOKEN-q1&page=2";
            var responseHeaders = new HttpHeaders();
            responseHeaders.Set("Location", "https://app.example.test/cb?LOC-OPAQUE-l2#access_token=LOC-FRAG-l3");
            responseHeaders.Set("Content-Location", "https://app.example.test/c?CL-OPAQUE-c4#CL-FRAG-c5");
            responseHeaders.Set("Link", "<https://app.example.test/n?LINK-OPAQUE-k6#LINK-FRAG-k7>; rel=\"next\"");
            responseHeaders.Set("Refresh", "0; url=https://app.example.test/r?REF-OPAQUE-r8#REF-FRAG-r9");

            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, responseHeaders, Encoding.UTF8.GetBytes("file"));
            using (var transport = RecordTransport(inner))
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri(url));
                request.Headers.Set("Referer", "https://app.example.test/prev?REFERER-OPAQUE-p1#REFERER-FRAG-p2");
                Assert.IsNull(Dispatch(transport, request).Error);
                transport.SaveRecordings();
            }

            var text = File.ReadAllText(_path);
            foreach (var secret in new[]
                     {
                         "SIGNED-TOKEN-q1", "LOC-OPAQUE-l2", "LOC-FRAG-l3", "CL-OPAQUE-c4", "CL-FRAG-c5",
                         "LINK-OPAQUE-k6", "LINK-FRAG-k7", "REF-OPAQUE-r8", "REF-FRAG-r9", "REFERER-OPAQUE-p1",
                         "REFERER-FRAG-p2"
                     })
            {
                Assert.That(text, Does.Not.Contain(secret), "recording contains " + secret);
            }

            using var replay = ReplayTransport();
            var replayed = Dispatch(replay, new UHttpRequest(HttpMethod.GET, new Uri(url)));
            Assert.IsNull(replayed.Error);
            Assert.AreEqual("file", replayed.Body);
            Assert.AreEqual("https://app.example.test/cb?[REDACTED]", replayed.Headers.Get("Location"));
            Assert.AreEqual("<https://app.example.test/n?[REDACTED]>; rel=\"next\"", replayed.Headers.Get("Link"));
        }

        // #1086: the caller cancels while the recorder drains a streaming body; the inner transport's callback
        // wrapper reports that as an error, which must not become a recorded failure.
        [Test]
        public void CancelledDuringDrain_RecordsNoInteraction()
        {
            using var cts = new CancellationTokenSource();
            var source = new CancellingBodySource(cts);
            var inner = new CancellingTransport(source);
            var handler = new Collector();

            using (var transport = RecordTransport(inner))
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://stream.example.test/big"));
                Task.Run(async () =>
                        await transport.DispatchAsync(request, handler, new RequestContext(request), cts.Token))
                    .GetAwaiter().GetResult();
                transport.SaveRecordings();
            }

            Assert.IsTrue(cts.IsCancellationRequested);
            Assert.IsNotNull(handler.Error, "the caller still sees the failure");
            Assert.IsTrue(source.Disposed, "the recorder disposes the source it drained");
            Assert.That(File.ReadAllText(_path), Does.Not.Contain("\"RequestKey\""), "no entry is recorded");
        }

        // #1083: changing the policy after construction changes nothing in an existing transport.
        [Test]
        public void PolicyMutatedAfterConstruction_DoesNotChangeRedaction()
        {
            var policy = new RecordReplayRedactionPolicy();
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("ok"));
            using (var transport = RecordTransport(inner, policy))
            {
                policy.HeaderNames.Clear();
                policy.MatchSensitiveHeaderPatterns = false;
                policy.QueryParameterNames.Clear();
                policy.JsonBodyFieldNames.Clear();
                policy.RedactedValue = "CHANGED-PLACEHOLDER";

                var headers = new HttpHeaders();
                headers.Set("Authorization", "Bearer HEADER-SECRET-h1");
                headers.Set("Content-Type", "application/json");
                var request = new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://api.example.test/login?token=QUERY-SECRET-q1"),
                    headers,
                    Encoding.UTF8.GetBytes("{\"password\":\"BODY-SECRET-b1\"}"));
                Assert.IsNull(Dispatch(transport, request).Error);
                transport.SaveRecordings();
            }

            var decoded = DecodedRecording();
            Assert.That(decoded, Does.Not.Contain("HEADER-SECRET-h1"));
            Assert.That(decoded, Does.Not.Contain("QUERY-SECRET-q1"));
            Assert.That(decoded, Does.Not.Contain("BODY-SECRET-b1"));
            Assert.That(decoded, Does.Not.Contain("CHANGED-PLACEHOLDER"));
            Assert.That(decoded, Does.Contain(RecordReplayRedactionPolicy.DefaultRedactedValue));
        }

        // #1083: a null placeholder is replaced by the default instead of failing the form redaction.
        [Test]
        public void NullRedactedValue_UsesTheDefaultPlaceholder()
        {
            var policy = new RecordReplayRedactionPolicy { RedactedValue = null };
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("ok"));
            using (var transport = RecordTransport(inner, policy))
            {
                var headers = new HttpHeaders();
                headers.Set("Content-Type", "application/x-www-form-urlencoded");
                var request = new UHttpRequest(
                    HttpMethod.POST,
                    new Uri("https://api.example.test/login"),
                    headers,
                    Encoding.UTF8.GetBytes("user=a&password=FORM-SECRET-f1"));
                Assert.IsNull(Dispatch(transport, request).Error);
                transport.SaveRecordings();
            }

            var decoded = DecodedRecording();
            Assert.That(decoded, Does.Not.Contain("FORM-SECRET-f1"));
            Assert.That(decoded, Does.Contain("password=" + Uri.EscapeDataString(RecordReplayRedactionPolicy.DefaultRedactedValue)));
        }

        // Review of #1447: with no field names to redact, a form body that is not UTF-8 is hashed as is when it
        // is recorded, as the replay key (which skips redaction then) expects, so the request still replays.
        [Test]
        public void NonUtf8FormBody_WithNoFieldNamesToRedact_StillReplays()
        {
            var policy = new RecordReplayRedactionPolicy();
            policy.QueryParameterNames.Clear();
            policy.JsonBodyFieldNames.Clear();
            var latin1Form = new byte[] { 0x6E, 0x61, 0x6D, 0x65, 0x3D, 0x63, 0x61, 0x66, 0xE9 }; // "name=caf\xE9"

            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("form"));
            using (var transport = RecordTransport(inner, policy))
            {
                Assert.IsNull(Dispatch(transport, FormPost(latin1Form)).Error);
                transport.SaveRecordings();
            }

            using var replay = ReplayTransport(policy);
            var replayed = Dispatch(replay, FormPost(latin1Form));
            Assert.IsNull(replayed.Error, replayed.Error?.Message);
            Assert.AreEqual("form", replayed.Body);
        }

        // #1086: an error typed Cancelled that the inner transport reports after the caller cancelled is not
        // recorded either, even when it carries no OperationCanceledException.
        [Test]
        public void CancelledErrorAfterCallerCancel_RecordsNoInteraction()
        {
            using var cts = new CancellationTokenSource();
            var handler = new Collector();

            using (var transport = RecordTransport(new CancelledErrorTransport(cts)))
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://stream.example.test/cancel"));
                Task.Run(async () =>
                        await transport.DispatchAsync(request, handler, new RequestContext(request), cts.Token))
                    .GetAwaiter().GetResult();
                transport.SaveRecordings();
            }

            Assert.IsNotNull(handler.Error, "the caller still sees the failure");
            Assert.AreEqual(UHttpErrorType.Cancelled, handler.Error.HttpError.Type);
            Assert.That(File.ReadAllText(_path), Does.Not.Contain("\"RequestKey\""), "no entry is recorded");
        }

        private static UHttpRequest FormPost(byte[] body)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "application/x-www-form-urlencoded");
            return new UHttpRequest(HttpMethod.POST, new Uri("https://api.example.test/form"), headers, body);
        }

        private void Record(UHttpRequest request)
        {
            Record(null, request);
        }

        private void Record(List<string> logs, UHttpRequest request)
        {
            var inner = new MockTransport();
            inner.EnqueueResponse(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("uploaded"));
            using var transport = new RecordReplayTransport(
                inner,
                new RecordReplayTransportOptions
                {
                    Mode = RecordReplayMode.Record,
                    RecordingPath = _path,
                    Logger = logs != null ? logs.Add : (Action<string>)null
                });
            var result = Dispatch(transport, request);
            Assert.IsNull(result.Error);
            transport.SaveRecordings();
        }

        private RecordReplayTransport RecordTransport(IHttpTransport inner, RecordReplayRedactionPolicy policy = null)
        {
            var options = new RecordReplayTransportOptions { Mode = RecordReplayMode.Record, RecordingPath = _path };
            if (policy != null)
                options.RedactionPolicy = policy;
            return new RecordReplayTransport(inner, options);
        }

        private RecordReplayTransport ReplayTransport(RecordReplayRedactionPolicy policy = null)
        {
            var options = new RecordReplayTransportOptions { Mode = RecordReplayMode.Replay, RecordingPath = _path };
            if (policy != null)
                options.RedactionPolicy = policy;
            return new RecordReplayTransport(innerTransport: null, options);
        }

        private static UHttpRequest Upload(byte[] body)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "application/octet-stream");
            return new UHttpRequest(HttpMethod.POST, new Uri("https://upload.example.test/blob"), headers, body);
        }

        private static UHttpRequest StreamUpload(Stream stream)
        {
            return Upload(null).WithStreamBody(stream);
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)((i * 31 + 7) & 0xFF);
            return bytes;
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                builder.Append(b.ToString("x2"));
            return builder.ToString();
        }

        // File text plus every base64 field decoded, so a secret hidden in a body is found too.
        private string DecodedRecording()
        {
            var text = File.ReadAllText(_path);
            var builder = new StringBuilder(text);
            foreach (Match match in Regex.Matches(text, "\"\\w*Base64\"\\s*:\\s*\"([^\"]*)\""))
                builder.Append('\n').Append(Encoding.UTF8.GetString(Convert.FromBase64String(match.Groups[1].Value)));
            return builder.ToString();
        }

        private static Collector Dispatch(RecordReplayTransport transport, UHttpRequest request)
        {
            var handler = new Collector();
            Task.Run(async () =>
                    await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None))
                .GetAwaiter().GetResult();
            return handler;
        }

        private sealed class Collector : IHttpHandler
        {
            public UHttpException Error { get; private set; }
            public string Body { get; private set; }
            public HttpHeaders Headers { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Headers = headers;
                using var stream = new MemoryStream();
                if (body != null)
                {
                    var buffer = new byte[4096];
                    int read;
                    while ((read = await body.ReadAsync(buffer, CancellationToken.None)) > 0)
                        stream.Write(buffer, 0, read);
                    await body.DisposeAsync();
                }

                Body = Encoding.UTF8.GetString(stream.ToArray());
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] data) : base(data)
            {
            }

            public override bool CanSeek => false;
        }

        // Like RawSocketTransport: callbacks go through the callback safety wrapper, which reports a callback
        // that throws (here the recorder rethrowing the caller's cancellation) as OnResponseError.
        private sealed class CancellingTransport : IHttpTransport
        {
            private readonly CancellingBodySource _source;

            internal CancellingTransport(CancellingBodySource source)
            {
                _source = source;
            }

            public async Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                var safeHandler = HandlerCallbackSafetyWrapper.Wrap(handler, context);
                safeHandler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", "application/octet-stream");
                await safeHandler.OnResponseStartAsync(200, headers, _source, context);
            }

            public ValueTask<UHttpResponse> SendAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }

        // Cancels the caller's token, then reports a Cancelled error with no inner exception.
        private sealed class CancelledErrorTransport : IHttpTransport
        {
            private readonly CancellationTokenSource _caller;

            internal CancelledErrorTransport(CancellationTokenSource caller)
            {
                _caller = caller;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                _caller.Cancel();
                handler.OnResponseError(
                    new UHttpException(new UHttpError(UHttpErrorType.Cancelled, "cancelled by the caller")),
                    context);
                return Task.CompletedTask;
            }

            public ValueTask<UHttpResponse> SendAsync(
                UHttpRequest request,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException();
            }

            public void Dispose()
            {
            }
        }

        // Streams one chunk, then cancels the caller's token and fails the next read with that cancellation.
        private sealed class CancellingBodySource : IResponseBodySource
        {
            private readonly CancellationTokenSource _caller;
            private int _reads;

            internal CancellingBodySource(CancellationTokenSource caller)
            {
                _caller = caller;
            }

            internal bool Disposed { get; private set; }

            public long? Length => null;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                if (_reads++ == 0)
                {
                    destination.Span.Slice(0, 100).Fill(0x41);
                    return new ValueTask<int>(100);
                }

                _caller.Cancel();
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("the recorder must drain with the caller's token");
            }

            public ValueTask DrainAsync(CancellationToken ct)
            {
                return default;
            }

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return default;
            }
        }
    }
}
