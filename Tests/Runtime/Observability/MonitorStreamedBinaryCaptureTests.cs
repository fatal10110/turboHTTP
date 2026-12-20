using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1055: a streamed body is classified as binary from its first bytes, so a binary body without a
    /// binary Content-Type buffers only the binary preview while it streams, and the bytes all captures in
    /// progress hold together stay within <see cref="MonitorInterceptor.MaxTotalCaptureBytes"/>.
    /// </summary>
    [TestFixture]
    public class MonitorStreamedBinaryCaptureTests
    {
        private const int ChunkSize = 32 * 1024;
        private const int PreviewBytes = 64 * 1024;

        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            MonitorInterceptor.CaptureEnabled = true;
            MonitorInterceptor.CaptureWithoutViewer = true;
            ResetLimits();
            MonitorInterceptor.ClearHistory();
        }

        [TearDown]
        public void TearDown()
        {
            ResetLimits();
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
        }

        [Test]
        public void StreamedBinaryBody_WithoutContentType_BuffersAtMostThePreview()
        {
            AssertAsync.Run(async () =>
            {
                var inFlightBefore = MonitorInterceptor.InFlightCaptureBytes;
                // 256 KB, a NUL in the first 512 bytes, and no Content-Type at all.
                var chunks = BuildChunks(8, nulOffset: 10);

                var body = await StartStreamedResponseAsync(chunks);
                await ReadAllAsync(body);

                var inFlight = MonitorInterceptor.InFlightCaptureBytes - inFlightBefore;
                Assert.That(inFlight, Is.GreaterThan(0), "the capture buffers the preview while the body streams");
                Assert.That(
                    inFlight,
                    Is.LessThanOrEqualTo(PreviewBytes),
                    "a body that looks binary must buffer at most BinaryPreviewBytes while it streams");

                await body.DisposeAsync();

                Assert.AreEqual(inFlightBefore, MonitorInterceptor.InFlightCaptureBytes, "completion releases the in-flight bytes");
                var evt = SingleEvent();
                Assert.IsTrue(evt.IsResponseBodyBinary);
                Assert.IsTrue(evt.IsResponseBodyTruncated);
                Assert.That(evt.ResponseBody.Length, Is.LessThanOrEqualTo(PreviewBytes));
                Assert.AreEqual(8 * ChunkSize, evt.OriginalResponseBodySize);
            });
        }

        [Test]
        public void StreamedBody_NulAfterTheDetectionSample_IsNotLimitedToThePreview()
        {
            AssertAsync.Run(async () =>
            {
                var inFlightBefore = MonitorInterceptor.InFlightCaptureBytes;
                // The event snapshot only sniffs the first 512 bytes, so a later NUL keeps the text limit.
                var chunks = BuildChunks(4, nulOffset: 1000);

                var body = await StartStreamedResponseAsync(chunks);
                await ReadAllAsync(body);

                Assert.AreEqual(4 * ChunkSize, MonitorInterceptor.InFlightCaptureBytes - inFlightBefore);

                await body.DisposeAsync();

                Assert.AreEqual(inFlightBefore, MonitorInterceptor.InFlightCaptureBytes);
                var evt = SingleEvent();
                Assert.IsFalse(evt.IsResponseBodyBinary);
                Assert.IsFalse(evt.IsResponseBodyTruncated);
                Assert.AreEqual(4 * ChunkSize, evt.ResponseBody.Length);
            });
        }

        [Test]
        public void ConcurrentStreamedCaptures_StayWithinTheTotalCaptureBudget()
        {
            AssertAsync.Run(async () =>
            {
                const long budget = 256 * 1024; // each body may use a quarter: 64 KB
                MonitorInterceptor.MaxTotalCaptureBytes = budget;
                var inFlightBefore = MonitorInterceptor.InFlightCaptureBytes;

                var bodies = new List<IResponseBodySource>();
                try
                {
                    for (var i = 0; i < 6; i++)
                    {
                        var body = await StartStreamedResponseAsync(BuildChunks(2, nulOffset: -1));
                        bodies.Add(body);
                        await ReadAllAsync(body);
                    }

                    Assert.That(
                        MonitorInterceptor.InFlightCaptureBytes - inFlightBefore,
                        Is.LessThanOrEqualTo(budget),
                        "captures in progress must not hold more than MaxTotalCaptureBytes together");
                }
                finally
                {
                    foreach (var body in bodies)
                        await body.DisposeAsync();
                }

                Assert.AreEqual(inFlightBefore, MonitorInterceptor.InFlightCaptureBytes, "every capture releases its bytes once");
            });
        }

        [Test]
        public void StreamedBody_AbortedWithoutDispose_ReleasesTheInFlightBytes()
        {
            AssertAsync.Run(async () =>
            {
                var inFlightBefore = MonitorInterceptor.InFlightCaptureBytes;
                var body = await StartStreamedResponseAsync(BuildChunks(4, nulOffset: -1));
                var buffer = new byte[ChunkSize];
                Assert.AreEqual(ChunkSize, await body.ReadAsync(buffer, CancellationToken.None));
                Assert.AreEqual(ChunkSize, await body.ReadAsync(buffer, CancellationToken.None));
                Assert.AreEqual(2 * ChunkSize, MonitorInterceptor.InFlightCaptureBytes - inFlightBefore);

                // A dropped streamed response is aborted from its finalizer (UHttpStreamingResponse
                // .AbortDroppedBody) and never disposed: the reservation must not outlive it.
                body.Abort();

                Assert.AreEqual(
                    inFlightBefore,
                    MonitorInterceptor.InFlightCaptureBytes,
                    "an aborted body releases its in-flight capture bytes without a dispose");

                await body.DisposeAsync();

                Assert.AreEqual(
                    inFlightBefore,
                    MonitorInterceptor.InFlightCaptureBytes,
                    "a dispose after the abort must not release the bytes a second time");
                var evt = SingleEvent();
                Assert.IsTrue(evt.IsResponseBodyTruncated);
                Assert.AreEqual(2 * ChunkSize, evt.ResponseBody.Length, "the prefix buffered before the abort is kept");
            });
        }

        private static async Task<IResponseBodySource> StartStreamedResponseAsync(List<ReadOnlyMemory<byte>> chunks)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/blob"));
            var sink = new CapturingHandler();
            var handler = new MonitorHandler(sink, request);
            var context = new RequestContext(request);
            long length = 0;
            foreach (var chunk in chunks)
                length += chunk.Length;

            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(
                200,
                new HttpHeaders(),
                new MockResponseBodySource(chunks, length, HttpHeaders.Empty, exposeBufferedData: false),
                context);
            Assert.IsNotNull(sink.Body, "the Monitor handler forwards the streamed body");
            return sink.Body;
        }

        private static async Task ReadAllAsync(IResponseBodySource body)
        {
            var buffer = new byte[ChunkSize];
            while (await body.ReadAsync(buffer, CancellationToken.None) > 0)
            {
            }
        }

        private static List<ReadOnlyMemory<byte>> BuildChunks(int count, int nulOffset)
        {
            var chunks = new List<ReadOnlyMemory<byte>>(count);
            for (var i = 0; i < count; i++)
            {
                var chunk = new byte[ChunkSize];
                for (var j = 0; j < chunk.Length; j++)
                    chunk[j] = (byte)'a';
                if (i == 0 && nulOffset >= 0)
                    chunk[nulOffset] = 0;
                chunks.Add(chunk);
            }

            return chunks;
        }

        private static HttpMonitorEvent SingleEvent()
        {
            var history = new List<HttpMonitorEvent>();
            MonitorInterceptor.GetHistorySnapshot(history);
            Assert.AreEqual(1, history.Count);
            return history[0];
        }

        private static void ResetLimits()
        {
            MonitorInterceptor.RedactionPolicy = null;
            MonitorInterceptor.MaxTotalCaptureBytes = 32L * 1024 * 1024;
            MonitorInterceptor.MaxCaptureSizeBytes = 5 * 1024 * 1024;
            MonitorInterceptor.BinaryPreviewBytes = PreviewBytes;
            MonitorInterceptor.HistoryCapacity = 1000;
        }

        private sealed class CapturingHandler : IHttpHandler
        {
            internal IResponseBodySource Body { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Body = body;
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
