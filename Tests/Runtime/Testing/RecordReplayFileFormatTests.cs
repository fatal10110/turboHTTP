using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// The bytes of a recording file (#1085): the entry-by-entry writer produces what one serialization of the whole
    /// file produced before it.
    /// </summary>
    [TestFixture]
    public class RecordReplayFileFormatTests
    {
        // Written by the recorder that serialized the whole file at once (main 2a920e3a), for RecordSample. The salt,
        // the keyed digests and the timestamps differ in every recording and are masked, see Mask.
        private const string Golden =
            "{\"Version\":2,\"CreatedUtcTicks\":0,\"UpdatedUtcTicks\":0,\"Entries\":[" +
            "{\"Sequence\":1,\"RequestKey\":\"GET|https://api.example.test/blob|accept=*/*;|sha256:empty\"," +
            "\"Method\":\"GET\",\"Url\":\"https://api.example.test/blob\"," +
            "\"RequestHeaders\":{\"Accept\":[\"*/*\"]},\"RequestBodyHash\":\"sha256:empty\",\"RequestBodyBase64\":null," +
            "\"StatusCode\":200,\"ResponseHeaders\":{\"Content-Type\":[\"application/octet-stream\"],\"X-Multi\":[\"one\",\"say \\\"two\\\" \\\\ caf\u00e9\"],\"Set-Cookie\":[\"[REDACTED]\"]},\"ResponseBodyBase64\":\"APv//j4/gA==\"," +
            "\"Error\":null,\"ThrowsException\":false,\"TimestampUtcTicks\":0}," +
            "{\"Sequence\":2,\"RequestKey\":\"POST|https://api.example.test/token?access_token=[REDACTED]&q=%C3%A9|content-type=application/x-www-form-urlencoded;|hmac-sha256:DIGEST\"," +
            "\"Method\":\"POST\",\"Url\":\"https://api.example.test/token?access_token=[REDACTED]&q=%C3%A9\"," +
            "\"RequestHeaders\":{\"Content-Type\":[\"application/x-www-form-urlencoded\"],\"Authorization\":[\"[REDACTED]\"]},\"RequestBodyHash\":\"hmac-sha256:DIGEST\",\"RequestBodyBase64\":\"dXNlcj1hbGljZSZwYXNzd29yZD0lNUJSRURBQ1RFRCU1RA==\"," +
            "\"StatusCode\":201,\"ResponseHeaders\":{\"Content-Type\":[\"application/json\"],\"Content-Length\":[\"46\"]},\"ResponseBodyBase64\":\"eyJhY2Nlc3NfdG9rZW4iOiJbUkVEQUNURURdIiwibiI6WzEsMi41LG51bGxdfQ==\"," +
            "\"Error\":null,\"ThrowsException\":false,\"TimestampUtcTicks\":0}," +
            "{\"Sequence\":3,\"RequestKey\":\"DELETE|https://api.example.test/items/7||sha256:empty\"," +
            "\"Method\":\"DELETE\",\"Url\":\"https://api.example.test/items/7\"," +
            "\"RequestHeaders\":{},\"RequestBodyHash\":\"sha256:empty\",\"RequestBodyBase64\":null," +
            "\"StatusCode\":204,\"ResponseHeaders\":{},\"ResponseBodyBase64\":null," +
            "\"Error\":null,\"ThrowsException\":false,\"TimestampUtcTicks\":0}," +
            "{\"Sequence\":4,\"RequestKey\":\"GET|https://api.example.test/reset||sha256:empty\"," +
            "\"Method\":\"GET\",\"Url\":\"https://api.example.test/reset\"," +
            "\"RequestHeaders\":{},\"RequestBodyHash\":\"sha256:empty\",\"RequestBodyBase64\":null," +
            "\"StatusCode\":0,\"ResponseHeaders\":{},\"ResponseBodyBase64\":null," +
            "\"Error\":{\"Type\":\"NetworkError\",\"Message\":\"reset: \\\"peer\\\"\\r\\n\\ttab \\u0001 \u20ac \ud83d\ude00 lone \ufffd end\",\"StatusCode\":500},\"ThrowsException\":true,\"TimestampUtcTicks\":0}," +
            "{\"Sequence\":5,\"RequestKey\":\"GET|https://api.example.test/gateway||sha256:empty\"," +
            "\"Method\":\"GET\",\"Url\":\"https://api.example.test/gateway\"," +
            "\"RequestHeaders\":{},\"RequestBodyHash\":\"sha256:empty\",\"RequestBodyBase64\":null," +
            "\"StatusCode\":0,\"ResponseHeaders\":{},\"ResponseBodyBase64\":null," +
            "\"Error\":{\"Type\":\"HttpError\",\"Message\":\"bad gateway\",\"StatusCode\":502},\"ThrowsException\":true,\"TimestampUtcTicks\":0}" +
            "],\"KeySalt\":\"SALT\"}";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-format-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [Test]
        public void Recording_IsByteForByteTheFileWrittenBefore()
        {
            RecordSample();

            var bytes = File.ReadAllBytes(_path);
            Assert.AreEqual((byte)'{', bytes[0], "no byte order mark");
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            Assert.AreEqual(Golden, Mask(text));
        }

        [Test]
        public void EmptyRecording_IsByteForByteTheFileWrittenBefore()
        {
            using (var transport = new RecordReplayTransport(new MockTransport(), Options(RecordReplayMode.Record)))
                transport.SaveRecordings();

            Assert.AreEqual(
                "{\"Version\":2,\"CreatedUtcTicks\":0,\"UpdatedUtcTicks\":0,\"Entries\":[],\"KeySalt\":\"SALT\"}",
                Mask(File.ReadAllText(_path)));
        }

        // Every base64 padding, and bodies below, at and above the 12 KiB the writer encodes at a time.
        [Test]
        public void Bodies_OfEveryChunkBoundary_AreWrittenAsOneBase64String()
        {
            var sizes = new[] { 0, 1, 2, 3, 12287, 12288, 12289, 24576, 100001 };
            var inner = new MockTransport();
            foreach (var size in sizes)
                inner.EnqueueResponse(HttpStatusCode.OK, body: Pattern(size, 7));

            using (var transport = new RecordReplayTransport(inner, Options(RecordReplayMode.Record)))
            {
                foreach (var size in sizes)
                    Assert.IsNull(Dispatch(transport, Post(size)).Error);
                transport.SaveRecordings();
            }

            var text = File.ReadAllText(_path);
            var root = LiteJsonSerializer.Instance.Deserialize<Dictionary<string, object>>(text);
            var entries = (List<object>)root["Entries"];
            Assert.AreEqual(sizes.Length, entries.Count);
            for (int i = 0; i < sizes.Length; i++)
            {
                var entry = (Dictionary<string, object>)entries[i];
                Assert.AreEqual(Base64(Pattern(sizes[i], 3)), entry["RequestBodyBase64"], "request " + sizes[i]);
                Assert.AreEqual(Base64(Pattern(sizes[i], 7)), entry["ResponseBodyBase64"], "response " + sizes[i]);
            }

            // One serialization of the whole document, as the recorder wrote it before.
            Assert.AreEqual(LiteJsonSerializer.Instance.Serialize(root, typeof(object)), text);
        }

        [Test]
        public void FileWrittenBefore_StillReplays()
        {
            // The masked salt is dropped: the key of the replayed request holds no digest.
            File.WriteAllText(
                _path,
                Golden.Replace(",\"KeySalt\":\"SALT\"", string.Empty),
                new UTF8Encoding(false));

            using var replay = new RecordReplayTransport(null, Options(RecordReplayMode.Replay));
            var opaque = Dispatch(replay, OpaqueGet());
            Assert.IsNull(opaque.Error, opaque.Error?.Message);
            CollectionAssert.AreEqual(OpaqueBody, opaque.Body);
        }

        private static readonly byte[] OpaqueBody = { 0x00, 0xFB, 0xFF, 0xFE, 0x3E, 0x3F, 0x80 };

        private void RecordSample()
        {
            var inner = new MockTransport();

            var opaqueHeaders = new HttpHeaders();
            opaqueHeaders.Set("Content-Type", "application/octet-stream");
            opaqueHeaders.Add("X-Multi", "one");
            opaqueHeaders.Add("X-Multi", "say \"two\" \\ caf\u00e9");
            opaqueHeaders.Add("Set-Cookie", "sid=secret");
            inner.EnqueueResponse(HttpStatusCode.OK, opaqueHeaders, OpaqueBody);

            var jsonHeaders = new HttpHeaders();
            jsonHeaders.Set("Content-Type", "application/json");
            var json = Encoding.UTF8.GetBytes("{\"access_token\":\"secret\",\"n\":[1,2.5,null]}");
            jsonHeaders.Set("Content-Length", json.Length.ToString());
            inner.EnqueueResponse(HttpStatusCode.Created, jsonHeaders, json);

            inner.EnqueueResponse(HttpStatusCode.NoContent);
            inner.EnqueueError(new UHttpError(
                UHttpErrorType.NetworkError,
                "reset: \"peer\"\r\n\ttab \u0001 \u20ac \ud83d\ude00 lone " + new string((char)0xD83D, 1) + " end"));
            inner.EnqueueError(new UHttpError(
                UHttpErrorType.HttpError, "bad gateway", statusCode: HttpStatusCode.BadGateway));

            using var transport = new RecordReplayTransport(inner, Options(RecordReplayMode.Record));
            Dispatch(transport, OpaqueGet());

            var formHeaders = new HttpHeaders();
            formHeaders.Set("Content-Type", "application/x-www-form-urlencoded");
            formHeaders.Set("Authorization", "Bearer secret");
            Dispatch(transport, new UHttpRequest(
                HttpMethod.POST,
                new Uri("https://api.example.test/token?access_token=secret&q=%C3%A9"),
                formHeaders,
                Encoding.UTF8.GetBytes("user=alice&password=secret")));

            Dispatch(transport, new UHttpRequest(HttpMethod.DELETE, new Uri("https://api.example.test/items/7")));
            Dispatch(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.test/reset")));
            Dispatch(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.test/gateway")));
            transport.SaveRecordings();
        }

        private static string Mask(string text)
        {
            text = Regex.Replace(text, "\"KeySalt\":\"[A-Za-z0-9+/]{43}=\"", "\"KeySalt\":\"SALT\"");
            text = Regex.Replace(text, "UtcTicks\":[0-9]{18}", "UtcTicks\":0");
            return Regex.Replace(text, "hmac-sha256:[0-9a-f]{64}", "hmac-sha256:DIGEST");
        }

        private static string Base64(byte[] body)
        {
            return body.Length == 0 ? null : Convert.ToBase64String(body);
        }

        private static byte[] Pattern(int length, int seed)
        {
            var bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((i * seed) ^ (i >> 8));
            return bytes;
        }

        private static UHttpRequest OpaqueGet()
        {
            var headers = new HttpHeaders();
            headers.Set("Accept", "*/*");
            return new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.test/blob"), headers);
        }

        private static UHttpRequest Post(int size)
        {
            return new UHttpRequest(
                HttpMethod.POST,
                new Uri("https://api.example.test/upload?size=" + size),
                new HttpHeaders(),
                Pattern(size, 3));
        }

        private RecordReplayTransportOptions Options(RecordReplayMode mode)
        {
            return new RecordReplayTransportOptions
            {
                Mode = mode,
                RecordingPath = _path,
                AutoFlushOnDispose = false
            };
        }

        private static Collector Dispatch(RecordReplayTransport transport, UHttpRequest request)
        {
            var handler = new Collector();
            AssertAsync.Run(() =>
                transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None));
            return handler;
        }

        private sealed class Collector : IHttpHandler
        {
            public UHttpException Error { get; private set; }
            public byte[] Body { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Assert.IsTrue(body.TryGetBufferedData(out var data));
                Body = data.ToArray();
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
