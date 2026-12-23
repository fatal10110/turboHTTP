#if NETCOREAPP
using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;
using TurboHTTP.Tests.WebSocket;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Memory of Record mode (#1085): bytes held at once while one response is recorded, and bytes the save allocates.
    /// Compiled for .NET only, where the per-thread allocation counter is exact and the shared array pool reports
    /// every rent and return.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayMemoryTests
    {
        private const int BodySize = 512 * 1024;

        // The 16 KiB drain chunk, the unused end of the last drain segment, headers, keys and state machines.
        private const int Overhead = 64 * 1024;

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-memory-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        // Every copy counts, pooled or not: the drain buffer, the copy handed to the caller and the stored body.
        [TestCase(true, 2, TestName = "StreamedResponse_IsHeldAtMostTwiceWhileRecorded")]
        [TestCase(false, 1, TestName = "BufferedResponse_IsCopiedOnceWhileRecorded")]
        public void RecordedResponse_PeakCopies(bool streamed, int maxCopies)
        {
            var payload = Pattern(BodySize);
            using var transport = new RecordReplayTransport(new BodyTransport(payload, streamed), Options());
            using var meter = new HeldBytesMeter();
            long maxPeak = (long)maxCopies * BodySize + Overhead;

            // Until a run is within the bound, at most 20 times: see the meter.
            for (int attempt = 0; attempt < 20 && (attempt == 0 || meter.Peak > maxPeak); attempt++)
            {
                var handler = new ComparingHandler(payload);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://memory.example.test/" + attempt));
                var context = new RequestContext(request);

                meter.StartOnThisThread();
                var dispatch = transport.DispatchAsync(request, handler, context, CancellationToken.None);
                meter.Stop();

                Assert.IsTrue(dispatch.IsCompletedSuccessfully, "test premise: the exchange runs on this thread");
                Assert.IsTrue(handler.SameBody, "the caller receives the body");
            }

            TestContext.WriteLine(
                $"[#1085] {BodySize} bytes, streamed {streamed}: peak {meter.Peak} bytes rented and allocated " +
                $"({(double)meter.Peak / BodySize:0.000}x)");
            Assert.GreaterOrEqual(meter.Peak, BodySize, "test premise: the meter sees the arrays");
            Assert.LessOrEqual(meter.Peak, maxPeak, "peak bytes rented and allocated");
        }

        [Test]
        public void Save_AllocatesLessThanOneBody()
        {
            const int responses = 8;
            using var transport = new RecordReplayTransport(
                new BodyTransport(Pattern(BodySize), streamed: false), Options());
            for (int i = 0; i < responses; i++)
            {
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://memory.example.test/" + i));
                AssertAsync.Run(() => transport.DispatchAsync(
                    request, new ComparingHandler(null), new RequestContext(request), CancellationToken.None));
            }

            long start = GC.GetAllocatedBytesForCurrentThread();
            transport.SaveRecordings();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

            long fileBytes = new FileInfo(_path).Length;
            TestContext.WriteLine($"[#1085] saving a {fileBytes}-byte recording allocated {allocated} bytes");
            Assert.Greater(fileBytes, (long)responses * BodySize * 4 / 3, "test premise: every body is in the file");
            Assert.Less(allocated, BodySize, "neither the file nor a body may become one string");
        }

        private RecordReplayTransportOptions Options()
        {
            return new RecordReplayTransportOptions
            {
                Mode = RecordReplayMode.Record,
                RecordingPath = _path,
                AutoFlushOnDispose = false
            };
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((i * 31) ^ (i >> 9));
            return bytes;
        }

        private sealed class BodyTransport : IHttpTransport
        {
            private readonly byte[] _payload;
            private readonly bool _streamed;

            internal BodyTransport(byte[] payload, bool streamed)
            {
                _payload = payload;
                _streamed = streamed;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", "application/octet-stream");
                return handler.OnResponseStartAsync(
                    (int)HttpStatusCode.OK,
                    headers,
                    new RecordReplayTestBodySource(_payload, _streamed, chunkSize: 16 * 1024),
                    context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        private sealed class ComparingHandler : IHttpHandler
        {
            private readonly byte[] _expected;

            internal ComparingHandler(byte[] expected)
            {
                _expected = expected;
            }

            internal bool SameBody { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                SameBody = body.TryGetBufferedData(out var data) &&
                           (_expected == null || data.Span.SequenceEqual(_expected));
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
#endif
