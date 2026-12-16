using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    public partial class CacheInterceptorTests
    {
        [Test]
        public void CacheInterceptor_StreamingResponse_CachesAfterNaturalEof()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");
                int callCount = 0;

                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                        (int)HttpStatusCode.OK,
                        headers,
                        new MockResponseBodySource(
                            new[]
                            {
                                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes("pay"),
                                Encoding.UTF8.GetBytes("load")
                            },
                            length: 7,
                            trailers: HttpHeaders.Empty,
                            exposeBufferedData: false),
                        ctx).AsTask();
                });

                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/stream-cache"));

                using var first = await pipeline.ExecuteAsync(request, new RequestContext(request));
                Assert.AreEqual("payload", first.GetBodyAsString());

                await WaitUntilAsync(
                    async () => await storage.GetCountAsync().ConfigureAwait(false) == 1,
                    TimeSpan.FromSeconds(1),
                    "Streaming cache store did not complete.");

                using var second = await pipeline.ExecuteAsync(request, new RequestContext(request));
                Assert.AreEqual(1, callCount);
                Assert.AreEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual("payload", second.GetBodyAsString());
            });
        }

        [Test]
        public void CacheInterceptor_StreamingResponse_DisposedBeforeEof_IsNotCached()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");

                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                        (int)HttpStatusCode.OK,
                        headers,
                        new MockResponseBodySource(
                            new[]
                            {
                                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes("first-"),
                                Encoding.UTF8.GetBytes("second")
                            },
                            length: null,
                            trailers: HttpHeaders.Empty,
                            exposeBufferedData: false),
                        ctx).AsTask();
                });

                var pipeline = new InterceptorPipeline(new[] { middleware }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/stream-abandon"));
                var context = new RequestContext(request);

                // The handler disposed the body before the pipeline returned, so the store decision is made. The
                // next lookup waits for any store queued for this key (TryLookupAsync), so a stored abandoned
                // prefix would be served as a HIT without a second transport call (#1333).
                await pipeline.Pipeline(request, new PartialReadAndDisposeHandler(5), context, CancellationToken.None);

                var bufferedPipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                using var second = await bufferedPipeline.ExecuteAsync(request, new RequestContext(request));
                Assert.AreEqual(2, callCount);
                Assert.AreNotEqual("HIT", second.Headers.Get("X-Cache"));
                Assert.AreEqual("first-second", second.GetBodyAsString());
            });
        }

        [Test]
        public void CacheInterceptor_KnownLengthAboveLimit_SkipsCachingWithoutBlockingResponse()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var middleware = new CacheInterceptor(new CachePolicy
                {
                    Storage = storage,
                    MaxCacheableResponseBodyBytes = 4
                });

                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");

                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                        (int)HttpStatusCode.OK,
                        headers,
                        new MockResponseBodySource(
                            new[]
                            {
                                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes("payload")
                            },
                            length: 7,
                            trailers: HttpHeaders.Empty,
                            exposeBufferedData: false),
                        ctx).AsTask();
                });

                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/known-limit"));

                using var first = await pipeline.ExecuteAsync(request, new RequestContext(request));
                using var second = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual("payload", first.GetBodyAsString());
                Assert.AreEqual("payload", second.GetBodyAsString());
                Assert.AreEqual(2, callCount);
                Assert.AreEqual(0, await storage.GetCountAsync().ConfigureAwait(false));
            });
        }

        [Test]
        public void CacheInterceptor_UnknownLengthAboveLimit_DetachesAccumulatorAndDeliversFullResponse()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var middleware = new CacheInterceptor(new CachePolicy
                {
                    Storage = storage,
                    MaxCacheableResponseBodyBytes = 4
                });

                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");

                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                        (int)HttpStatusCode.OK,
                        headers,
                        new MockResponseBodySource(
                            new[]
                            {
                                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes("pay"),
                                Encoding.UTF8.GetBytes("load")
                            },
                            length: null,
                            trailers: HttpHeaders.Empty,
                            exposeBufferedData: false),
                        ctx).AsTask();
                });

                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/unknown-limit"));

                using var first = await pipeline.ExecuteAsync(request, new RequestContext(request));
                using var second = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual("payload", first.GetBodyAsString());
                Assert.AreEqual("payload", second.GetBodyAsString());
                Assert.AreEqual(2, callCount);
                Assert.AreEqual(0, await storage.GetCountAsync().ConfigureAwait(false));
            });
        }

        [Test]
        public void CacheInterceptor_StreamingAccumulatorWriteFailure_DetachesAndDeliversFullResponse()
        {
            AssertAsync.Run(async () =>
            {
                var storage = new MemoryCacheStorage();
                var middleware = new CacheInterceptor(new CachePolicy { Storage = storage });
                middleware.StreamingAccumulatorFactory = () => new ThrowAfterBytesAccumulator(3);

                var headers = new HttpHeaders();
                headers.Set("Cache-Control", "max-age=60");

                int callCount = 0;
                var transport = new CallbackTransport((req, handler, ctx, ct) =>
                {
                    Interlocked.Increment(ref callCount);
                    handler.OnRequestStart(req, ctx);
                    return handler.OnResponseStartAsync(
                        (int)HttpStatusCode.OK,
                        headers,
                        new MockResponseBodySource(
                            new[]
                            {
                                (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes("pay"),
                                Encoding.UTF8.GetBytes("load")
                            },
                            length: null,
                            trailers: HttpHeaders.Empty,
                            exposeBufferedData: false),
                        ctx).AsTask();
                });

                var pipeline = new TestInterceptorPipeline(new[] { middleware }, transport);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/write-failure"));

                // The first body is read and disposed before ExecuteAsync returns, so its store decision is made;
                // the second lookup waits for any store queued for this key (TryLookupAsync), so a background
                // store of the first response would be served as a HIT without a second transport call (#1333).
                using var first = await pipeline.ExecuteAsync(request, new RequestContext(request));
                using var second = await pipeline.ExecuteAsync(request, new RequestContext(request));

                Assert.AreEqual("payload", first.GetBodyAsString());
                Assert.AreEqual("payload", second.GetBodyAsString());
                Assert.AreEqual(2, callCount);
                Assert.AreEqual(0, await storage.GetCountAsync().ConfigureAwait(false));
            });
        }

        private sealed class CallbackTransport : IHttpTransport
        {
            private readonly Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> _dispatch;

            internal CallbackTransport(Func<UHttpRequest, IHttpHandler, RequestContext, CancellationToken, Task> dispatch)
            {
                _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                return _dispatch(request, handler, context, cancellationToken);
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

        private sealed class PartialReadAndDisposeHandler : IHttpHandler
        {
            private readonly int _bytesToRead;

            internal PartialReadAndDisposeHandler(int bytesToRead)
            {
                _bytesToRead = bytesToRead;
            }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Assert.NotNull(body);

                var buffer = new byte[_bytesToRead];
                var read = await body.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                Assert.Greater(read, 0);
                await body.DisposeAsync().ConfigureAwait(false);
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail("Unexpected error: " + error);
            }
        }

        private sealed class ThrowAfterBytesAccumulator : IStreamingCacheAccumulator
        {
            private readonly int _byteLimit;
            private SegmentedBuffer _buffer = new SegmentedBuffer();
            private int _written;

            internal ThrowAfterBytesAccumulator(int byteLimit)
            {
                _byteLimit = byteLimit;
            }

            public long Length => _buffer?.Length ?? 0;

            public void Write(ReadOnlySpan<byte> chunk)
            {
                var remaining = _byteLimit - _written;
                if (remaining <= 0)
                    throw new IOException("Simulated tee accumulator failure.");

                if (chunk.Length > remaining)
                {
                    _buffer.Write(chunk.Slice(0, remaining));
                    _written += remaining;
                    throw new IOException("Simulated tee accumulator failure.");
                }

                _buffer.Write(chunk);
                _written += chunk.Length;
            }

            public SegmentedBuffer DetachBuffer()
            {
                var buffer = _buffer;
                _buffer = null;
                return buffer;
            }

            public void Dispose()
            {
                _buffer?.Dispose();
                _buffer = null;
            }
        }
    }
}
