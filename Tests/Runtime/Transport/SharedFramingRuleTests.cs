using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #1376: the WebSocket handshake error-body reader and the HTTP/1.1 parser share one chunk-size
    /// line rule (RFC 9112 sections 7.1 and 7.1.1, <c>HttpFieldSyntax.TryParseChunkSizeLine</c>) and
    /// one Content-Length rule (RFC 9110 section 8.6, RFC 9112 section 6.3), so the same bytes get
    /// the same verdict on both paths: the body is read, or the framing is rejected.
    /// </summary>
    [TestFixture]
    public sealed class SharedFramingRuleTests
    {
        private const string Body = "hello";
        private static readonly Uri HandshakeUri = new Uri("ws://localhost/framing");

        [TestCase("5\r\n", true)]
        [TestCase("05;name=value\r\n", true)]
        [TestCase("5 ;name=\"quoted\"\r\n", true)]
        [TestCase("5;\r\n", false)]
        [TestCase("5 \r\n", false)]
        [TestCase("5;name=\r\n", false)]
        [TestCase("+5\r\n", false)]
        [TestCase("5\n", false)]
        [TestCase("5;bad\u0001ext\r\n", false)]
        public void MalformedChunkSizeLine_SameVerdictOnBothPaths(string sizeLine, bool accepted)
        {
            AssertAsync.Run(async () =>
            {
                var head = "HTTP/1.1 403 Forbidden\r\nTransfer-Encoding: chunked\r\n\r\n";
                var wire = head + sizeLine + Body + "\r\n0\r\n\r\n";

                var http = await HttpVerdictAsync(wire);
                var webSocket = await WebSocketVerdictAsync(wire);

                Assert.AreEqual(accepted, http, "HTTP/1.1 parser verdict");
                Assert.AreEqual(accepted, webSocket, "WebSocket error-body verdict");
            });
        }

        [Test]
        public void OverlongChunkSizeLine_SameVerdictOnBothPaths()
        {
            AssertAsync.Run(async () =>
            {
                var sizeLine = "5;" + new string('a', 300) + "\r\n";
                var wire = "HTTP/1.1 403 Forbidden\r\nTransfer-Encoding: chunked\r\n\r\n" +
                    sizeLine + Body + "\r\n0\r\n\r\n";

                Assert.IsFalse(await HttpVerdictAsync(wire), "HTTP/1.1 parser verdict");
                Assert.IsFalse(await WebSocketVerdictAsync(wire), "WebSocket error-body verdict");
            });
        }

        [TestCase("Content-Length: 5\r\n", true)]
        [TestCase("Content-Length: 5, 5\r\n", true)]
        [TestCase("Content-Length: 5\r\nContent-Length: 5\r\n", true)]
        [TestCase("Content-Length: 5, 6\r\n", false)]
        [TestCase("Content-Length: 5\r\nContent-Length: 6\r\n", false)]
        [TestCase("Content-Length: 5,\r\n", false)]
        [TestCase("Content-Length: x5\r\n", false)]
        public void ContentLength_SameVerdictOnBothPaths(string lengthLines, bool accepted)
        {
            AssertAsync.Run(async () =>
            {
                var wire = "HTTP/1.1 403 Forbidden\r\n" + lengthLines + "\r\n" + Body;

                Assert.AreEqual(accepted, await HttpVerdictAsync(wire), "HTTP/1.1 parser verdict");
                Assert.AreEqual(accepted, await WebSocketVerdictAsync(wire), "WebSocket error-body verdict");
            });
        }

        // True when the parser returned exactly the body; false when it rejected the framing.
        private static async Task<bool> HttpVerdictAsync(string wire)
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(wire), writable: false);
            ParsedResponse parsed;
            try
            {
                parsed = await Http11ResponseParser.ParseAsync(stream, HttpMethod.GET, CancellationToken.None);
            }
            catch (Http11ResponseException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }

            var bytes = parsed.SegmentedBody != null ? parsed.SegmentedBody.ToArray() : parsed.Body.ToArray();
            if (parsed.SegmentedBody != null || parsed.BodyFromPool)
                parsed.ReleaseBodyBuffers();
            Assert.AreEqual(Body, Encoding.ASCII.GetString(bytes), "An accepted body must be read exactly.");
            return true;
        }

        // True when the validator kept exactly the body; false when it skipped or stopped reading it.
        private static async Task<bool> WebSocketVerdictAsync(string wire)
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(wire), writable: false);
            var request = WebSocketHandshake.BuildRequest(HandshakeUri);
            var result = await WebSocketHandshakeValidator.ValidateAsync(
                stream,
                request,
                CancellationToken.None,
                maxErrorBodyBytes: 4096);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(403, result.StatusCode);
            if (result.ErrorBodyText == Body)
                return true;

            Assert.IsEmpty(result.ErrorBodyText ?? string.Empty, "A rejected framing must not keep a partial body.");
            return false;
        }
    }
}
