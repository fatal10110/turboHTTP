using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1062: a read that completes after <see cref="ObservedResponseBodySource.DisposeAsync"/> ran the dispose
    /// callback must not run the chunk callback, which would write into (or re-rent) the pooled capture and
    /// preview buffers the dispose callback already returned.
    /// </summary>
    [TestFixture]
    public class ObservedBodyDisposeRaceTests
    {
        private static readonly byte[] Chunk = { 1, 2, 3, 4 };

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void ReadCompletingAfterDispose_SkipsChunkCallback_AndStillForwardsTheBytes()
        {
            AssertAsync.Run(async () =>
            {
                var inner = new GatedBodySource();
                var buffersReturned = false;
                var chunksAfterReturn = 0;
                var chunks = 0;
                var disposeCallbacks = 0;
                var observed = new ObservedResponseBodySource(
                    inner,
                    onChunkRead: _ =>
                    {
                        chunks++;
                        if (buffersReturned)
                            chunksAfterReturn++;
                    },
                    onDispose: _ =>
                    {
                        disposeCallbacks++;
                        buffersReturned = true;
                    });

                var buffer = new byte[16];
                var read = observed.ReadAsync(buffer, CancellationToken.None).AsTask();
                Assert.IsFalse(read.IsCompleted, "the inner read is held open");

                await observed.DisposeAsync();
                Assert.AreEqual(1, disposeCallbacks);

                inner.Release(Chunk);
                Assert.AreEqual(Chunk.Length, await read, "the reader still gets the bytes it read");

                Assert.AreEqual(0, chunksAfterReturn, "no chunk callback after the dispose callback returned the buffers");
                Assert.AreEqual(0, chunks);
                Assert.AreEqual(1, disposeCallbacks);
            });
        }

        [Test]
        public void LoggingBodyPreview_ReadCompletingAfterDispose_LeavesNoPooledBufferRented()
        {
            AssertAsync.Run(async () =>
            {
                var activeBefore = ByteArrayPool.GetDiagnostics().ActiveCount;

                var inner = new GatedBodySource(firstChunk: Chunk);
                var sink = new CapturingHandler();
                var logging = new LoggingInterceptor(
                    log: _ => { },
                    logLevel: LoggingInterceptor.LogLevel.Detailed,
                    logBody: true);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/race"));
                DispatchFunc terminal = (req, handler, context, ct) =>
                {
                    handler.OnRequestStart(req, context);
                    return handler.OnResponseStartAsync(200, new HttpHeaders(), inner, context).AsTask();
                };

                await logging.Wrap(terminal)(request, sink, new RequestContext(request), CancellationToken.None);
                var body = sink.Body;
                Assert.IsNotNull(body, "the logging handler forwards the streamed body");

                var buffer = new byte[16];
                // First chunk: the preview buffer is rented from ByteArrayPool.
                Assert.AreEqual(Chunk.Length, await body.ReadAsync(buffer, CancellationToken.None));

                var lateRead = body.ReadAsync(buffer, CancellationToken.None).AsTask();
                Assert.IsFalse(lateRead.IsCompleted, "the second read is held open");

                // The dispose callback logs the completion and returns the preview buffer.
                await body.DisposeAsync();

                inner.Release(Chunk);
                Assert.AreEqual(Chunk.Length, await lateRead);

                Assert.AreEqual(
                    activeBefore,
                    ByteArrayPool.GetDiagnostics().ActiveCount,
                    "a chunk completing after dispose must not rent a preview buffer nobody returns");
            });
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

        /// <summary>
        /// Streamed body whose first read returns <c>firstChunk</c> at once (when given) and whose next read
        /// stays pending until <see cref="Release"/>.
        /// </summary>
        private sealed class GatedBodySource : IResponseBodySource
        {
            private readonly TaskCompletionSource<byte[]> _gate =
                new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            private byte[] _firstChunk;

            internal GatedBodySource(byte[] firstChunk = null)
            {
                _firstChunk = firstChunk;
            }

            public long? Length => null;

            internal void Release(byte[] chunk) => _gate.TrySetResult(chunk);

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

            public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                byte[] chunk;
                if (_firstChunk != null)
                {
                    chunk = _firstChunk;
                    _firstChunk = null;
                }
                else
                {
                    chunk = await _gate.Task.ConfigureAwait(false);
                }

                chunk.CopyTo(destination);
                return chunk.Length;
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync() => default;
        }
    }
}
