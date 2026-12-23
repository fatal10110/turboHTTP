using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #707: the refusal also ends the last stream of the connection, which closes at once. An upload still in
    /// progress then fails on the closed connection, and the refusal must still decide about the replay.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        private const int DefaultWindow = 65535;

        private static readonly string s_largeBody = new string('x', 200000);

        [Test]
        public void Http11Required_GoAway_ReplaysPostBlockedOnSendWindow([Values] bool viaProxy)
        {
            RunProtocolTest(viaProxy, TunnelHttp2(), GoAwayUnprocessedAsync, async (origin, ct) =>
            {
                origin.AnswerAfterBodyBytes = DefaultWindow;
                await AssertBodyAsync(
                    origin.SendAsync(HttpMethod.POST, "/one", Upload(s_largeBody), ct, out var context),
                    "http/1.1 POST /one " + s_largeBody);

                Assert.IsTrue(HasEvent(context, "TransportH2Http11RequiredRetry"));
                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        [Test]
        public void Http11Required_Reset_ReplaysPutBlockedOnSendWindow()
        {
            RunProtocolTest(viaProxy: false, new Http2Options(), ResetAsync, async (origin, ct) =>
            {
                origin.AnswerAfterBodyBytes = DefaultWindow;
                await AssertBodyAsync(
                    origin.SendAsync(HttpMethod.PUT, "/one", Upload(s_largeBody), ct, out var context),
                    "http/1.1 PUT /one " + s_largeBody);

                Assert.IsTrue(HasEvent(context, "TransportH2Http11RequiredRetry"));
                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        [Test]
        public void Http11Required_Reset_PostBlockedOnSendWindowReportsTheReset()
        {
            RunProtocolTest(viaProxy: false, new Http2Options(), ResetAsync, async (origin, ct) =>
            {
                origin.AnswerAfterBodyBytes = DefaultWindow;
                UHttpException failure = null;
                try
                {
                    using var response = await origin.SendAsync(HttpMethod.POST, "/one", Upload(s_largeBody), ct);
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure, "the POST must fail");
                Assert.AreEqual(UHttpErrorType.NetworkError, failure.HttpError.Type);
                StringAssert.Contains("RST_STREAM: Http11Required", failure.HttpError.Message);
                Assert.AreEqual(0, origin.Http11Requests.Count, "the POST must not be replayed");
            });
        }

        /// <summary>The close of the connection fails a DATA write that is in progress.</summary>
        [Test]
        public void Http11Required_ReplaysUploadWhoseWriteFailsOnTheClose([Values] bool goAway)
        {
            Func<Http2FrameCodec, ObservedRequest, CancellationToken, Task> refuse = ResetAsync;
            if (goAway)
                refuse = GoAwayUnprocessedAsync;
            RunProtocolTest(viaProxy: false, new Http2Options(), refuse, async (origin, ct) =>
            {
                origin.AnswerAfterBodyBytes = 16384;
                origin.BlockHttp2WritesAfter = 40000;
                var method = goAway ? HttpMethod.POST : HttpMethod.PUT;
                await AssertBodyAsync(
                    origin.SendAsync(method, "/one", Upload(s_largeBody), ct, out var context),
                    $"http/1.1 {method} /one " + s_largeBody);

                Assert.IsTrue(HasEvent(context, "TransportH2Http11RequiredRetry"));
                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.Http11Only);
            });
        }

        /// <summary>The same for a graceful GOAWAY (RFC 9113 Section 6.8): the replay stays on HTTP/2.</summary>
        [Test]
        public void GoAwayNoError_ReplaysUnprocessedPostBlockedOnSendWindow()
        {
            int answered = 0;
            RunProtocolTest(viaProxy: false, new Http2Options(), (codec, request, ct) =>
                Interlocked.Increment(ref answered) == 1
                    ? codec.WriteFrameAsync(GoAway(0, Http2ErrorCode.NoError), ct)
                    : RespondAsync(codec, request, ct),
            async (origin, ct) =>
            {
                origin.AnswerAfterBodyBytes = DefaultWindow;
                await AssertBodyAsync(
                    origin.SendAsync(HttpMethod.POST, "/one", Upload(s_largeBody), ct, out var context), "POST /one");

                Assert.IsTrue(HasEvent(context, "TransportH2RetryUnprocessed"));
                origin.AssertOffers(AlpnProtocols.H2AndHttp11, AlpnProtocols.H2AndHttp11);
            });
        }

        /// <summary>Answers each request once <paramref name="bodyBytes"/> bytes of its DATA arrived.</summary>
        private static async Task ServeUploadsAsync(
            Http2FrameCodec codec,
            int bodyBytes,
            Func<Http2FrameCodec, ObservedRequest, Task> onUpload,
            CancellationToken ct)
        {
            var decoder = new HpackDecoder();
            ObservedRequest request = null;
            int received = 0;
            while (true)
            {
                var frame = await codec.ReadFrameAsync(16384, ct);
                if (frame.Type == Http2FrameType.Headers)
                {
                    var fields = decoder.Decode(frame.Payload, 0, frame.Length);
                    request = new ObservedRequest
                    {
                        StreamId = frame.StreamId,
                        Method = fields.First(f => f.Item1 == ":method").Item2,
                        Path = fields.First(f => f.Item1 == ":path").Item2
                    };
                    received = 0;
                }
                else if (frame.Type == Http2FrameType.Data && request != null)
                {
                    received += frame.Length;
                    if (received < bodyBytes)
                        continue;

                    var answered = request;
                    request = null;
                    await onUpload(codec, answered);
                }
            }
        }

        /// <summary>
        /// A socket whose send buffer is full: a write past the limit completes only when the stream is
        /// closed, with an I/O error.
        /// </summary>
        private sealed class BlockingWriteStream : Stream
        {
            private readonly Stream _inner;
            private readonly int _limit;
            private readonly TaskCompletionSource<bool> _closed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _written;

            public BlockingWriteStream(Stream inner, int limit)
            {
                _inner = inner;
                _limit = limit;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                if (Interlocked.Add(ref _written, buffer.Length) > _limit)
                {
                    await _closed.Task;
                    throw new IOException("closed");
                }

                await _inner.WriteAsync(buffer, ct);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), ct).AsTask();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
                _inner.ReadAsync(buffer, ct);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                _inner.ReadAsync(buffer, offset, count, ct);

            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                    _closed.TrySetResult(true);
                }

                base.Dispose(disposing);
            }
        }
    }
}
