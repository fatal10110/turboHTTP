using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #653: one received-field rule (<see cref="ResponseFieldValidator"/>) for the HTTP/1.1 header
    /// and trailer paths and the HTTP/2 header and trailer paths. The cross-protocol cases send the
    /// same field through both parsers and expect the same verdict.
    /// </summary>
    [TestFixture]
    public class ResponseFieldValidatorTests
    {
        // ---- the validator itself ----

        [TestCase("x-ok", "yes", "h1", "header", "Accept")]
        [TestCase("X-Upper", "yes", "h1", "header", "Accept")]
        [TestCase("X-Upper", "yes", "h2", "header", "Reject")]
        [TestCase("x-empty", "", "h2", "header", "Accept")]
        [TestCase("x-obs-text", "caf\u00E9", "h2", "header", "Accept")]
        [TestCase("", "v", "h1", "header", "Reject")]
        [TestCase("x a", "v", "h1", "trailer", "Reject")]
        [TestCase("x(a", "v", "h2", "header", "Reject")]
        [TestCase("x-a", "a\tb", "h2", "trailer", "Accept")]
        [TestCase("x-a", "a\u0001b", "h2", "header", "Reject")]
        [TestCase("x-a", "a\u007Fb", "h1", "trailer", "Reject")]
        [TestCase("x-a", " a", "h2", "trailer", "Reject")]
        [TestCase("x-a", "a\t", "h2", "header", "Reject")]
        [TestCase("transfer-encoding", "chunked", "h1", "header", "Accept")]
        [TestCase("transfer-encoding", "chunked", "h1", "trailer", "Drop")]
        [TestCase("transfer-encoding", "chunked", "h2", "trailer", "Reject")]
        [TestCase("connection", "close", "h2", "header", "Reject")]
        [TestCase("content-length", "1", "h2", "header", "Accept")]
        [TestCase("Content-Length", "1", "h1", "trailer", "Drop")]
        [TestCase("content-length", "1", "h2", "trailer", "Drop")]
        [TestCase("authorization", "a\rb", "h2", "trailer", "Reject")]
        public void Validate_ReturnsVerdict(
            string name,
            string value,
            string protocolName,
            string sectionName,
            string expectedName)
        {
            var protocol = protocolName == "h2" ? ResponseFieldProtocol.Http2 : ResponseFieldProtocol.Http11;
            var section = sectionName == "trailer" ? ResponseFieldSection.Trailer : ResponseFieldSection.Header;
            var expected = ParseVerdict(expectedName);
            var verdict = ResponseFieldValidator.Validate(name, value, protocol, section, out var reason);

            Assert.AreEqual(expected, verdict);
            if (expected == ResponseFieldVerdict.Reject)
            {
                Assert.IsNotNull(reason);
                if (value.Length > 1)
                    Assert.IsFalse(reason.Contains(value), "the reason never echoes the value");
            }
            else
            {
                Assert.IsNull(reason);
            }
        }

        // ---- the same field through HTTP/1.1 and HTTP/2 ----

        [TestCase("content-length", "1", true, "Drop")]
        [TestCase("authorization", "secret", true, "Drop")]
        [TestCase("host", "other.example", true, "Drop")]
        [TestCase("x-checksum", "abc", true, "Accept")]
        [TestCase("x-a(", "v", true, "Reject")]
        [TestCase("x-a", "a\u0000b", true, "Reject")]
        [TestCase("x-a", "a\u0001b", true, "Reject")]
        [TestCase("x-a", "a\u007Fb", true, "Reject")]
        [TestCase("authorization", "a\u0001b", true, "Reject")]
        [TestCase("x-checksum", "abc", false, "Accept")]
        [TestCase("x-a{", "v", false, "Reject")]
        [TestCase("x-a", "a\u0001b", false, "Reject")]
        [TestCase("x-a", "a\u007Fb", false, "Reject")]
        public void SameField_SameVerdict_OnHttp11AndHttp2(
            string name,
            string value,
            bool inTrailers,
            string expectedName)
        {
            var expected = ParseVerdict(expectedName);
            AssertAsync.Run(async () =>
            {
                var http11 = await ObserveHttp11Async(name, value, inTrailers);
                var http2 = await ObserveHttp2Async(name, value, inTrailers);

                Assert.AreEqual(expected, http11, "HTTP/1.1");
                Assert.AreEqual(expected, http2, "HTTP/2");
            });
        }

        // ---- HTTP/1.1 trailer lines share the header field-line grammar ----

        [TestCase("X-A : v")]
        [TestCase("X-A\t: v")]
        [TestCase("MissingColon")]
        [TestCase(": empty-name")]
        [TestCase(" folded-continuation")]
        public void Http11_MalformedTrailerLine_RejectsLikeAHeaderLine(string line)
        {
            var trailer = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\nA\r\n0\r\n" +
                          line + "\r\n\r\n";
            var header = "HTTP/1.1 200 OK\r\nX-First: 1\r\n" + line + "\r\nContent-Length: 0\r\n\r\n";

            AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseHttp11Async(trailer));
            AssertAsync.ThrowsAsync<Http11ResponseException>(async () => await ParseHttp11Async(header));
        }

        [Test]
        public void Http11_AddResponseTrailer_DropsProhibitedAndThrowsOnMalformed()
        {
            var trailers = new HttpHeaders();

            Assert.IsFalse(Http11ResponseParser.AddResponseTrailer(trailers, "Content-Length: 1"));
            Assert.IsTrue(Http11ResponseParser.AddResponseTrailer(trailers, "X-Ok:  yes "));
            Assert.Throws<Http11ResponseException>(() => Http11ResponseParser.AddResponseTrailer(trailers, "X-A : v"));
            Assert.AreEqual(1, trailers.Count);
            Assert.AreEqual("yes", trailers.Get("X-Ok"));
        }

        private static ResponseFieldVerdict ParseVerdict(string name)
        {
            switch (name)
            {
                case "Accept": return ResponseFieldVerdict.Accept;
                case "Drop": return ResponseFieldVerdict.Drop;
                case "Reject": return ResponseFieldVerdict.Reject;
                default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }
        }

        private static async Task<ResponseFieldVerdict> ObserveHttp11Async(string name, string value, bool inTrailers)
        {
            string line = name + ": " + value;
            string response = inTrailers
                ? "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\nA\r\n0\r\n" + line + "\r\n\r\n"
                : "HTTP/1.1 200 OK\r\n" + line + "\r\nContent-Length: 0\r\n\r\n";

            ParsedResponse parsed;
            try
            {
                parsed = await ParseHttp11Async(response);
            }
            catch (Http11ResponseException)
            {
                return ResponseFieldVerdict.Reject;
            }

            try
            {
                var fields = inTrailers ? parsed.Trailers : parsed.Headers;
                if (!fields.Contains(name))
                    return ResponseFieldVerdict.Drop;
                Assert.AreEqual(value, fields.Get(name));
                return ResponseFieldVerdict.Accept;
            }
            finally
            {
                parsed.ReleaseBodyBuffers();
            }
        }

        private static async Task<ParsedResponse> ParseHttp11Async(string response)
        {
            var bytes = new byte[response.Length];
            for (int i = 0; i < response.Length; i++)
                bytes[i] = (byte)response[i];

            using var ms = new MemoryStream(bytes);
            return await Http11ResponseParser.ParseAsync(ms, HttpMethod.GET, CancellationToken.None);
        }

        private static async Task<ResponseFieldVerdict> ObserveHttp2Async(string name, string value, bool inTrailers)
        {
            using var cts = new CancellationTokenSource(15000);
            var duplex = new TestDuplexStream();
            var conn = new Http2Connection(duplex.ClientStream, "test.example.com", 443,
                new Http2Options(), new StreamingOptions());
            try
            {
                var serverCodec = new Http2FrameCodec(duplex.ServerStream);
                var handshake = ServerHandshakeAsync(duplex.ServerStream, serverCodec, cts.Token);
                await conn.InitializeAsync(cts.Token);
                await handshake;

                var serverEncoder = new HpackEncoder();
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/a"));
                var task = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                var requestHeaders = await serverCodec.ReadFrameAsync(16384, cts.Token);
                int streamId = requestHeaders.StreamId;

                if (inTrailers)
                {
                    await WriteHeadersAsync(serverCodec, streamId,
                        serverEncoder.Encode(new List<(string, string)> { (":status", "200") }).ToArray(),
                        endStream: false, cts.Token);
                    await WriteHeadersAsync(serverCodec, streamId,
                        serverEncoder.Encode(new List<(string, string)> { (name, value) }).ToArray(),
                        endStream: true, cts.Token);
                }
                else
                {
                    await WriteHeadersAsync(serverCodec, streamId,
                        serverEncoder.Encode(new List<(string, string)> { (":status", "200"), (name, value) }).ToArray(),
                        endStream: true, cts.Token);
                }

                UHttpResponse response;
                try
                {
                    response = await task;
                }
                catch (UHttpException ex)
                {
                    StringAssert.Contains("Malformed HTTP/2 response", ex.HttpError.Message);
                    return ResponseFieldVerdict.Reject;
                }

                using (response)
                {
                    var fields = inTrailers ? response.Trailers : response.Headers;
                    if (!fields.Contains(name))
                        return ResponseFieldVerdict.Drop;
                    Assert.AreEqual(value, fields.Get(name));
                    return ResponseFieldVerdict.Accept;
                }
            }
            finally
            {
                conn.Dispose();
            }
        }

        private static async Task ServerHandshakeAsync(Stream serverStream, Http2FrameCodec codec, CancellationToken ct)
        {
            var preface = new byte[24];
            int read = 0;
            while (read < preface.Length)
            {
                int n = await serverStream.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new IOException("Unexpected end of stream");
                read += n;
            }

            await codec.ReadFrameAsync(16384, ct);
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = Array.Empty<byte>(),
                Length = 0
            }, ct);
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Settings,
                Flags = Http2FrameFlags.Ack,
                StreamId = 0,
                Payload = Array.Empty<byte>(),
                Length = 0
            }, ct);
            await codec.ReadFrameAsync(16384, ct);
        }

        private static Task WriteHeadersAsync(
            Http2FrameCodec codec,
            int streamId,
            byte[] block,
            bool endStream,
            CancellationToken ct)
        {
            var flags = Http2FrameFlags.EndHeaders;
            if (endStream)
                flags |= Http2FrameFlags.EndStream;

            return codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Headers,
                Flags = flags,
                StreamId = streamId,
                Payload = block,
                Length = block.Length
            }, ct);
        }
    }
}
