using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Records exchanges into a temporary file and replays them, with the parsed entries, every log line and the pooled
    /// buffer count at hand.
    /// </summary>
    internal sealed class RecordReplayRoundTrip : IDisposable
    {
        internal const string Url = "https://roundtrip.example.test/items";

        internal RecordReplayRoundTrip()
        {
            JsonModuleRegistration.EnsureRegistered();
            Path = System.IO.Path.Combine(
                TestTempPath.Root, "turbohttp-rr-roundtrip-" + Guid.NewGuid().ToString("N") + ".json");
        }

        internal string Path { get; }
        internal List<string> Logs { get; } = new List<string>();
        internal string[] MatchHeaderNames { get; set; }
        internal long MaxRecordBytes { get; set; } = RecordReplayTransport.DefaultMaxRecordBytes;
        internal RecordReplayMismatchPolicy MismatchPolicy { get; set; } = RecordReplayMismatchPolicy.Strict;

        /// <summary>Records the exchanges and saves. The save throws when the recording failed.</summary>
        internal void Record(params (UHttpRequest Request, Response Response)[] exchanges)
        {
            var inner = new ScriptedTransport();
            using var transport = new RecordReplayTransport(inner, Options(RecordReplayMode.Record));
            PoolLeakCheck.DrainFinalizers(); // the pool counters are process-wide (#1988)
            foreach (var (request, response) in exchanges)
            {
                inner.Next = response;
                var active = ByteArrayPool.GetDiagnostics().ActiveCount;
                Dispatch(transport, request);
                Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "pooled buffers returned once");
            }

            transport.SaveRecordings();
        }

        internal void Record(UHttpRequest request, string responseBody = "ok")
        {
            Record((request, Response.Text(responseBody)));
        }

        internal RecordReplayTransport OpenReplay()
        {
            return new RecordReplayTransport(null, Options(RecordReplayMode.Replay));
        }

        /// <summary>The replayed body, or the error message.</summary>
        internal static (string Body, string Error, HttpHeaders Headers) Dispatch(IHttpTransport transport, UHttpRequest request)
        {
            var handler = new Collector();
            AssertAsync.Run(() => transport.DispatchAsync(
                request, handler, new RequestContext(request), CancellationToken.None));
            return (handler.Body, handler.Error?.Message, handler.Headers);
        }

        internal (string Body, string Error, HttpHeaders Headers) Replay(UHttpRequest request)
        {
            using var replay = OpenReplay();
            return Dispatch(replay, request);
        }

        internal List<Entry> ReadEntries()
        {
            var entries = new List<Entry>();
            foreach (var entry in (List<object>)ReadRoot()["Entries"])
                entries.Add(new Entry((Dictionary<string, object>)entry));
            return entries;
        }

        internal Dictionary<string, object> ReadRoot()
        {
            return LiteJsonSerializer.Instance.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path));
        }

        internal void RewriteFile(Func<string, string> rewrite)
        {
            File.WriteAllText(Path, rewrite(File.ReadAllText(Path)));
        }

        /// <summary>Neither the file, a stored body (decoded, too) nor a log line holds the secret.</summary>
        internal void AssertHoldsNo(string secret)
        {
            StringAssert.DoesNotContain(secret, File.ReadAllText(Path));
            StringAssert.DoesNotContain(secret, string.Join("\n", Logs));
            foreach (var entry in ReadEntries())
            {
                foreach (var body in new[] { entry.RequestBody, entry.ResponseBody })
                {
                    if (body == null)
                        continue;
                    StringAssert.DoesNotContain(secret, Encoding.UTF8.GetString(body));
                    if (body.Length > 2 && body[0] == 0x1F && body[1] == 0x8B)
                        Assert.Fail("a gzip-coded body was stored next to a secret");
                }
            }
        }

        internal string Hmac(byte[] body)
        {
            using var hmac = new HMACSHA256(Convert.FromBase64String((string)ReadRoot()["KeySalt"]));
            return "hmac-sha256:" + Hex(hmac.ComputeHash(body));
        }

        internal static string Hex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        internal static UHttpRequest Post(byte[] body, params (string Name, string Value)[] headers)
        {
            var fields = new HttpHeaders();
            foreach (var (name, value) in headers)
            {
                if (value != null)
                    fields.Add(name, value);
            }

            return new UHttpRequest(HttpMethod.POST, new Uri(Url), fields, body);
        }

        internal static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

        /// <summary>Applies the codings of a Content-Encoding value in order; "deflate" is raw DEFLATE.</summary>
        internal static byte[] Encode(string codings, byte[] data)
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

        public void Dispose()
        {
            if (File.Exists(Path))
                File.Delete(Path);
        }

        private RecordReplayTransportOptions Options(RecordReplayMode mode)
        {
            return new RecordReplayTransportOptions
            {
                Mode = mode,
                RecordingPath = Path,
                MatchHeaderNames = MatchHeaderNames,
                MaxRecordBytes = MaxRecordBytes,
                MismatchPolicy = MismatchPolicy,
                AutoFlushOnDispose = false,
                Logger = Logs.Add
            };
        }

        internal sealed class Entry
        {
            private readonly Dictionary<string, object> _fields;

            internal Entry(Dictionary<string, object> fields)
            {
                _fields = fields;
            }

            internal string RequestKey => (string)_fields["RequestKey"];
            internal string RequestBodyHash => (string)_fields["RequestBodyHash"];
            internal byte[] RequestBody => Bytes("RequestBodyBase64");
            internal byte[] ResponseBody => Bytes("ResponseBodyBase64");

            internal string RequestHeader(string name) => Header("RequestHeaders", name);
            internal string ResponseHeader(string name) => Header("ResponseHeaders", name);

            private byte[] Bytes(string field)
            {
                return _fields.TryGetValue(field, out var value) && value is string text
                    ? Convert.FromBase64String(text)
                    : null;
            }

            private string Header(string field, string name)
            {
                foreach (var header in (Dictionary<string, object>)_fields[field])
                {
                    if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                        return string.Join("|", (List<object>)header.Value);
                }

                return null;
            }
        }

        internal sealed class Response
        {
            internal byte[] Body { get; private set; }
            internal HttpHeaders Headers { get; } = new HttpHeaders();

            /// <summary>The body fails at its first read.</summary>
            internal bool Fails { get; set; }

            internal static Response Text(string body) => Of(Utf8(body), ("Content-Type", "text/plain"));

            internal static Response Of(byte[] body, params (string Name, string Value)[] headers)
            {
                var response = new Response { Body = body };
                foreach (var (name, value) in headers)
                {
                    if (value != null)
                        response.Headers.Add(name, value);
                }

                return response;
            }
        }

        private sealed class ScriptedTransport : IHttpTransport
        {
            internal Response Next { get; set; }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var body = Next.Fails
                    ? (IResponseBodySource)new FailingBodySource()
                    : new RecordReplayTestBodySource(Next.Body, streamed: true, chunkSize: 4096);
                return handler.OnResponseStartAsync((int)HttpStatusCode.OK, Next.Headers, body, context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        private sealed class FailingBodySource : IResponseBodySource
        {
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

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => throw Reset();

            public ValueTask DrainAsync(CancellationToken ct) => throw Reset();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => throw Reset();

            public void Abort()
            {
            }

            public ValueTask DisposeAsync() => default;

            private static UHttpException Reset()
            {
                return new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "connection reset"));
            }
        }

        private sealed class Collector : IHttpHandler
        {
            internal string Body { get; private set; }
            internal HttpHeaders Headers { get; private set; }
            internal UHttpException Error { get; private set; }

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
                var received = new MemoryStream();
                var chunk = new byte[4096];
                int read;
                while ((read = await body.ReadAsync(chunk, CancellationToken.None)) > 0)
                    received.Write(chunk, 0, read);
                Body = Encoding.UTF8.GetString(received.ToArray());
                await body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
