using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #658: a message cut off by the end of the stream is one fault wherever the cut falls (RFC 9112
    /// Section 8), the body phase of the reader is an explicit step, and the framing decision has no
    /// side effect.
    /// </summary>
    [TestFixture]
    public class Http11TruncatedMessageTests
    {
        private const string Head = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n";
        private const string ChunkedBody = "5;ext=1\r\nhello\r\n3\r\nabc\r\n0\r\nX-Trailer: one\r\nX-Other: two\r\n\r\n";

        [TestCase(1)]
        [TestCase(4096)]
        public void BufferedChunkedBody_CutAnywhere_SameError(int bytesPerRead)
        {
            AssertSameErrorAtEveryCut(async wire =>
            {
                using var stream = new SlowStream(Head + wire, bytesPerRead);
                var parsed = await Http11ResponseParser.ParseAsync(stream, HttpMethod.GET, CancellationToken.None);
                ParsedResponsePool.Return(parsed);
            });
        }

        [TestCase(1)]
        [TestCase(4096)]
        public void StreamedChunkedBody_CutAnywhere_SameError(int bytesPerRead)
        {
            AssertSameErrorAtEveryCut(async wire =>
            {
                var reader = new BufferedStreamReader(new SlowStream(wire, bytesPerRead));
                reader.BeginBody();
                using var decoder = new Http11BodyDecoder(reader, Http11ResponseBodyKind.Chunked, null);
                var buffer = new byte[16];
                while (await decoder.ReadAsync(buffer, CancellationToken.None, CancellationToken.None) > 0)
                {
                }
            });
        }

        [Test]
        public void Head_CutAfterItsFirstByte_SameError()
        {
            string expected = BufferedStreamReader.CreateTruncatedMessageException().Message;
            for (int cut = 1; cut < Head.Length; cut++)
            {
                var ex = AssertAsync.ThrowsAsync<IOException>(() => ParseHeadAsync(Head.Substring(0, cut)));
                Assert.AreEqual(expected, ex.Message, "head cut after " + cut + " bytes");
            }
        }

        [TestCase("")]
        [TestCase("\r\n")]
        public void Head_CutBeforeTheStatusLine_IsNoResponse(string wire)
        {
            // Not a truncated message: this kind drives the stale-connection retry (#669).
            var ex = AssertAsync.ThrowsAsync<Http11ResponseException>(() => ParseHeadAsync(wire));
            Assert.AreEqual(Http11FailureKind.ClosedBeforeStatusLine, ex.Kind);
        }

        [Test]
        public void BodyRead_BeforeBeginBody_IsRefused()
        {
            AssertAsync.Run(async () =>
            {
                using var reader = new BufferedStreamReader(new SlowStream("5\r\nhello", 4096));
                using var head = new ParsedResponseHead(reader); // creating the head is not the transition
                var buffer = new byte[8];

                Assert.IsInstanceOf<InvalidOperationException>(await CaptureAsync(
                    () => reader.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)));
                Assert.IsInstanceOf<InvalidOperationException>(await CaptureAsync(
                    () => reader.ReadChunkSizeAsync(CancellationToken.None, 256).AsTask()));
                Assert.IsInstanceOf<InvalidOperationException>(await CaptureAsync(
                    () => reader.ReadExpectedCrlfAsync(CancellationToken.None).AsTask()));

                reader.BeginBody();
                Assert.AreEqual(5, await reader.ReadChunkSizeAsync(CancellationToken.None, 256));
            });
        }

        [TestCase(false, "chunked", true)]
        [TestCase(true, "chunked", true)]
        [TestCase(true, "identity", false)]
        public void DetermineBodyKind_DualFraming_ReportsTheDiscardAndLeavesTheHeaders(
            bool isHttp10, string transferEncoding, bool isChunked)
        {
            var headers = new HttpHeaders();
            headers.Add("Transfer-Encoding", transferEncoding);
            headers.Add("Content-Length", "5");

            var framing = Http11ResponseParser.DetermineBodyKind(HttpMethod.GET, 200, isHttp10, headers);

            Assert.AreEqual(
                isChunked ? Http11ResponseBodyKind.Chunked : Http11ResponseBodyKind.ReadToEnd,
                framing.Kind);
            Assert.IsTrue(framing.IsFaulty);
            Assert.IsTrue(framing.DiscardsContentLength);
            Assert.IsNull(framing.ContentLength);
            Assert.AreEqual("5", headers.Get("Content-Length"));
        }

        private static void AssertSameErrorAtEveryCut(Func<string, Task> readAsync)
        {
            string first = null;
            for (int cut = 0; cut < ChunkedBody.Length; cut++)
            {
                string wire = ChunkedBody.Substring(0, cut);
                var ex = AssertAsync.ThrowsAsync<IOException>(() => readAsync(wire));
                first ??= ex.Message;
                Assert.AreEqual(first, ex.Message, "body cut after " + cut + " bytes");
            }

            AssertAsync.Run(() => readAsync(ChunkedBody)); // the uncut body is complete
        }

        private static async Task ParseHeadAsync(string wire)
        {
            using var stream = new SlowStream(wire, 4096);
            using var head = await Http11ResponseParser.ParseHeadAsync(stream, HttpMethod.GET, CancellationToken.None);
        }

        private static async Task<Exception> CaptureAsync(Func<Task> operation)
        {
            try
            {
                await operation();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>Returns at most a fixed number of bytes per read.</summary>
        private sealed class SlowStream : MemoryStream
        {
            private readonly int _bytesPerRead;

            public SlowStream(string wire, int bytesPerRead)
                : base(Encoding.ASCII.GetBytes(wire), writable: false)
            {
                _bytesPerRead = bytesPerRead;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                base.ReadAsync(buffer, offset, Math.Min(count, _bytesPerRead), cancellationToken);
        }
    }
}
