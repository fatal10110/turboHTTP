using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// A streamed compressed body awaits its network source and never waits on it synchronously (#788), hands out
    /// decoded bytes as soon as the buffered input yields them (#791), and drains and disposes by delegating to the
    /// inner source instead of inflating the rest (#777). The source's pending reads are backed by an
    /// <see cref="IValueTaskSource{TResult}"/>: a synchronous <c>GetResult</c> on a pending read (the sync bridge the
    /// platform inflater used to reach on Unity's class library) is counted and fails that read instead of blocking,
    /// so the old code fails fast instead of hanging.
    /// </summary>
    public sealed class DecompressionAsyncFeedTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);
        private static readonly byte[] s_payload = CreatePayload(96 * 1024);

        // ---- #788 / #791: the inflater never pulls from the network ----

        [Test]
        public void StreamedRead_PendingSourceRead_IsAwaitedThenDeliversAsInputArrives()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(s_payload);
                // The first chunk is the 10-byte gzip member header only: the first body read needs network input.
                var source = new GatedBodySource(wire, firstChunkBytes: 10, chunkBytes: 1024);
                source.Release();
                var body = await StartAsync("gzip", source);
                try
                {
                    var buffer = new byte[s_payload.Length * 2];
                    var pending = source.PendingRead;
                    var read = body.ReadAsync(buffer, CancellationToken.None).AsTask();
                    await WithinGuard(pending, "The decoder never asked the source for more input.");

                    Assert.IsFalse(read.IsCompleted, "Nothing was decodable yet: the read must stay pending.");
                    Assert.AreEqual(0, source.BlockingWaits, "A pending source read was waited on synchronously.");

                    source.Release();
                    var first = await WithinGuard(read, "Released input did not complete the pending read.");
                    Assert.Greater(first, 0);
                    Assert.Less(first, s_payload.Length, "One chunk of input cannot decode the whole body.");
                    Assert.IsFalse(source.AllServed, "The read must return before the source served everything.");
                    CollectionAssert.AreEqual(
                        new ArraySegment<byte>(s_payload, 0, first),
                        new ArraySegment<byte>(buffer, 0, first));

                    Assert.AreEqual(0, source.BlockingWaits, "A pending source read was waited on synchronously.");
                }
                finally
                {
                    body.Abort();
                }
            }, Guard + Guard);
        }

        [TestCase("gzip")]
        [TestCase("deflate")]
        [TestCase("deflate, gzip")]
        public void StreamedRead_TricklingSource_DeliversDecodedBytesBeforeTheSourceEnds(string coding)
        {
            AssertAsync.Run(async () =>
            {
                var source = new GatedBodySource(Encode(s_payload, coding), firstChunkBytes: 512, chunkBytes: 512);
                source.Release();
                var body = await StartAsync(coding, source);
                try
                {
                    // Every read offers room for the whole body; a read may only return what the input so far decodes.
                    var buffer = new byte[s_payload.Length * 2];
                    var decoded = new MemoryStream();
                    var earlyReads = 0;
                    while (true)
                    {
                        var read = body.ReadAsync(buffer, CancellationToken.None).AsTask();
                        while (!read.IsCompleted)
                        {
                            var pending = source.PendingRead;
                            var winner = await Task.WhenAny(read, pending, Task.Delay(Guard)).ConfigureAwait(false);
                            if (ReferenceEquals(winner, pending))
                                source.Release();
                            else if (!ReferenceEquals(winner, read))
                                Assert.Fail("The streamed read neither completed nor asked the source for input.");
                        }

                        var count = await read.ConfigureAwait(false);
                        if (count == 0)
                            break;

                        if (!source.AllServed)
                            earlyReads++;

                        decoded.Write(buffer, 0, count);
                    }

                    Assert.AreEqual(0, source.BlockingWaits, "A pending source read was waited on synchronously.");
                    Assert.Greater(source.PendingReads, 0, "The source never held a read.");
                    Assert.Greater(
                        earlyReads,
                        1,
                        "Decoded bytes must be delivered while the compressed input still arrives, not at its end.");
                    CollectionAssert.AreEqual(s_payload, decoded.ToArray());
                    await body.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    body.Abort();
                }
            }, Guard + Guard);
        }

        // ---- #777: drain and dispose delegate to the inner source ----

        [Test]
        public void DisposeAsync_BeforeTheEnd_DisposesInnerWithoutReadingFurther()
        {
            AssertAsync.Run(async () =>
            {
                var source = new GatedBodySource(Gzip(s_payload), firstChunkBytes: 1024, chunkBytes: 1024);
                source.ReleaseAll();
                var body = await StartAsync("gzip", source);

                var read = await body.ReadAsync(new byte[256], CancellationToken.None);
                Assert.Greater(read, 0);
                var readsBeforeDispose = source.ReadCount;

                await WithinGuard(body.DisposeAsync().AsTask(), "DisposeAsync did not complete.");

                Assert.AreEqual(readsBeforeDispose, source.ReadCount, "DisposeAsync must not decode the rest.");
                Assert.AreEqual(1, source.DisposeCount, "DisposeAsync must hand the inner source its own dispose.");
                Assert.AreEqual(0, source.AbortCount);
                Assert.AreEqual(0, source.DrainCount);
                Exception afterDispose = null;
                try
                {
                    await body.ReadAsync(new byte[16], CancellationToken.None);
                }
                catch (Exception ex)
                {
                    afterDispose = ex;
                }

                Assert.IsInstanceOf<ObjectDisposedException>(afterDispose);
            });
        }

        [Test]
        public void DrainAsync_BeforeTheEnd_DelegatesToTheInnerDrain()
        {
            AssertAsync.Run(async () =>
            {
                var source = new GatedBodySource(Gzip(s_payload), firstChunkBytes: 1024, chunkBytes: 1024);
                source.ReleaseAll();
                var body = await StartAsync("gzip", source);

                Assert.Greater(await body.ReadAsync(new byte[256], CancellationToken.None), 0);
                var readsBeforeDrain = source.ReadCount;

                await body.DrainAsync(CancellationToken.None);

                Assert.AreEqual(1, source.DrainCount, "DrainAsync must delegate to the inner source.");
                Assert.AreEqual(readsBeforeDrain, source.ReadCount, "DrainAsync must not decode the rest.");
                Assert.AreEqual(0, await body.ReadAsync(new byte[16], CancellationToken.None), "A drained body is complete.");

                var trailers = await body.GetTrailersAsync(CancellationToken.None);
                Assert.AreSame(source.Trailers, trailers);
                Assert.AreEqual(readsBeforeDrain, source.ReadCount, "Trailers of a drained body decode nothing more.");

                await body.DisposeAsync();
                Assert.AreEqual(1, source.DisposeCount);
                Assert.AreEqual(0, source.AbortCount);
            });
        }

        [Test]
        public void GetTrailersAsync_BeforeTheEnd_DecodesTheRestAndChecksTheTrailer()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(s_payload);
                wire[wire.Length - 8] ^= 0xFF; // CRC-32 of the gzip trailer (RFC 1952 section 2.3.1)
                var source = new GatedBodySource(wire, firstChunkBytes: 1024, chunkBytes: 1024);
                source.ReleaseAll();
                var body = await StartAsync("gzip", source);

                Assert.Greater(await body.ReadAsync(new byte[256], CancellationToken.None), 0);

                UHttpException failure = null;
                try
                {
                    await body.GetTrailersAsync(CancellationToken.None);
                }
                catch (UHttpException ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure, "Trailers end the message: the rest is decoded and its CRC-32 checked.");
                Assert.AreEqual(0, source.DrainCount);
                Assert.AreEqual(1, source.AbortCount, "A body that fails validation aborts the inner source.");
            });
        }

        [Test]
        public void Abort_WhileInnerDisposes_AbortsInnerSourceOnce()
        {
            AssertAsync.Run(async () =>
            {
                var source = new GatedBodySource(Gzip(s_payload), firstChunkBytes: 1024, chunkBytes: 1024)
                {
                    HoldDispose = true
                };
                source.ReleaseAll();
                var body = await StartAsync("gzip", source);
                Assert.Greater(await body.ReadAsync(new byte[256], CancellationToken.None), 0);

                var dispose = body.DisposeAsync().AsTask();
                await WithinGuard(source.DisposeStarted, "DisposeAsync never reached the inner source.");
                Assert.IsFalse(dispose.IsCompleted);

                body.Abort();
                Assert.AreEqual(1, source.AbortCount, "Abort must reach the inner source while it disposes.");

                source.CompleteDispose();
                await WithinGuard(dispose, "DisposeAsync must complete once the inner dispose completes.");
                Assert.AreEqual(1, source.AbortCount, "The inner source is aborted exactly once.");
                Assert.AreEqual(1, source.DisposeCount);

                body.Abort();
                Assert.AreEqual(1, source.AbortCount, "Abort after dispose completed is a no-op.");
            }, Guard + Guard);
        }

        // ---- helpers ----

        private static async Task WithinGuard(Task task, string message)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Guard)).ConfigureAwait(false);
            if (!ReferenceEquals(winner, task))
                Assert.Fail(message);

            await task.ConfigureAwait(false);
        }

        private static async Task<T> WithinGuard<T>(Task<T> task, string message)
        {
            await WithinGuard((Task)task, message).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }

        private static async Task<IResponseBodySource> StartAsync(string coding, IResponseBodySource source)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/feed"));
            var context = new RequestContext(request);
            var capture = new CapturingHandler();
            var handler = new DecompressionHandler(capture, 1024 * 1024, CancellationToken.None);
            var headers = new HttpHeaders();
            headers.Set("Content-Encoding", coding);
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync(200, headers, source, context).ConfigureAwait(false);
            Assert.IsNull(capture.Error);
            Assert.AreNotSame(source, capture.Body, "The body must be decoded.");
            return capture.Body;
        }

        // Content-Encoding lists the codings in the order they were applied (RFC 9110 section 8.4).
        private static byte[] Encode(byte[] payload, string coding)
        {
            var data = payload;
            foreach (var token in coding.Split(','))
                data = token.Trim() == "gzip" ? Gzip(data) : Zlib(data);

            return data;
        }

        private static byte[] Gzip(byte[] payload)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write(payload, 0, payload.Length);

            return output.ToArray();
        }

        // zlib (RFC 1950): CMF/FLG header, raw DEFLATE data, Adler-32 of the uncompressed data (big-endian).
        private static byte[] Zlib(byte[] payload)
        {
            using var output = new MemoryStream();
            output.WriteByte(0x78);
            output.WriteByte(0x9C);
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(payload, 0, payload.Length);

            uint a = 1;
            uint b = 0;
            foreach (var value in payload)
            {
                a = (a + value) % 65521;
                b = (b + a) % 65521;
            }

            var adler = (b << 16) | a;
            output.WriteByte((byte)(adler >> 24));
            output.WriteByte((byte)(adler >> 16));
            output.WriteByte((byte)(adler >> 8));
            output.WriteByte((byte)adler);
            return output.ToArray();
        }

        private static byte[] CreatePayload(int length)
        {
            var bytes = new byte[length];
            var random = new Random(788);
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i % 5 == 0 ? random.Next(256) : 'a' + i * 7 % 23);

            return bytes;
        }

        /// <summary>
        /// A streaming body of unknown length whose bytes become readable chunk by chunk as the test releases them.
        /// A read with nothing released stays pending on an <see cref="IValueTaskSource{TResult}"/> until the next
        /// release, abort or cancellation; <c>GetResult</c> on that pending read counts a synchronous wait and fails.
        /// </summary>
        private sealed class GatedBodySource : IResponseBodySource, IValueTaskSource<int>
        {
            private readonly object _gate = new object();
            private readonly byte[] _data;
            private readonly int _firstChunkBytes;
            private readonly int _chunkBytes;
            private readonly TaskCompletionSource<bool> _disposeStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _disposeRelease =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            private ManualResetValueTaskSourceCore<int> _core;
            private TaskCompletionSource<bool> _pendingSignal = NewSignal();
            private Memory<byte> _pendingDestination;
            private CancellationTokenRegistration _pendingRegistration;
            private bool _pending;
            private bool _aborted;
            private int _released;
            private int _served;
            private int _readCount;
            private int _pendingReads;
            private int _blockingWaits;
            private int _abortCount;
            private int _disposeCount;
            private int _drainCount;

            internal GatedBodySource(byte[] data, int firstChunkBytes, int chunkBytes)
            {
                _data = data;
                _firstChunkBytes = firstChunkBytes;
                _chunkBytes = chunkBytes;
                _core.RunContinuationsAsynchronously = true;
            }

            internal bool HoldDispose { get; set; }

            internal HttpHeaders Trailers { get; } = new HttpHeaders();

            internal Task DisposeStarted => _disposeStarted.Task;

            internal Task PendingRead
            {
                get
                {
                    lock (_gate)
                        return _pendingSignal.Task;
                }
            }

            internal bool AllServed
            {
                get
                {
                    lock (_gate)
                        return _served == _data.Length;
                }
            }

            internal int ReadCount => Volatile.Read(ref _readCount);

            internal int PendingReads => Volatile.Read(ref _pendingReads);

            internal int BlockingWaits => Volatile.Read(ref _blockingWaits);

            internal int AbortCount => Volatile.Read(ref _abortCount);

            internal int DisposeCount => Volatile.Read(ref _disposeCount);

            internal int DrainCount => Volatile.Read(ref _drainCount);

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

            internal void Release()
            {
                CancellationTokenRegistration registration;
                lock (_gate)
                {
                    var chunk = _released == 0 ? _firstChunkBytes : _chunkBytes;
                    _released = Math.Min(_data.Length, _released + chunk);
                    if (!_pending)
                        return;

                    var count = Serve(_pendingDestination.Span);
                    registration = EndPending();
                    _core.SetResult(count);
                }

                registration.Dispose();
            }

            internal void ReleaseAll()
            {
                lock (_gate)
                    _released = _data.Length;
            }

            internal void CompleteDispose()
            {
                _disposeRelease.TrySetResult(true);
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _readCount);
                lock (_gate)
                {
                    if (_aborted)
                        throw new IOException("The gated source was aborted.");
                    if (_pending)
                        throw new InvalidOperationException("Concurrent read on a body source.");

                    if (_served == _data.Length)
                        return new ValueTask<int>(0);

                    if (_served < _released)
                        return new ValueTask<int>(Serve(destination.Span));

                    _core.Reset();
                    _pending = true;
                    _pendingDestination = destination;
                    Interlocked.Increment(ref _pendingReads);
                    var version = _core.Version;
                    if (ct.CanBeCanceled)
                        _pendingRegistration = ct.Register(() => FailPending(new OperationCanceledException(ct)));

                    _pendingSignal.TrySetResult(true);
                    return new ValueTask<int>(this, version);
                }
            }

            public async ValueTask DrainAsync(CancellationToken ct)
            {
                Interlocked.Increment(ref _drainCount);
                await Task.Yield();
                lock (_gate)
                {
                    _released = _data.Length;
                    _served = _data.Length;
                }
            }

            public void Abort()
            {
                Interlocked.Increment(ref _abortCount);
                FailPending(new IOException("The gated source was aborted."));
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return new ValueTask<HttpHeaders>(Trailers);
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCount);
                _disposeStarted.TrySetResult(true);
                return HoldDispose ? new ValueTask(_disposeRelease.Task) : default;
            }

            public int GetResult(short token)
            {
                if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
                {
                    Interlocked.Increment(ref _blockingWaits);
                    throw new InvalidOperationException("A pending body read was waited on synchronously.");
                }

                return _core.GetResult(token);
            }

            public ValueTaskSourceStatus GetStatus(short token)
            {
                return _core.GetStatus(token);
            }

            public void OnCompleted(
                Action<object> continuation,
                object state,
                short token,
                ValueTaskSourceOnCompletedFlags flags)
            {
                _core.OnCompleted(continuation, state, token, flags);
            }

            private void FailPending(Exception error)
            {
                CancellationTokenRegistration registration;
                lock (_gate)
                {
                    _aborted |= error is IOException;
                    if (!_pending)
                        return;

                    registration = EndPending();
                    _core.SetException(error);
                }

                registration.Dispose();
            }

            // Caller holds _gate.
            private int Serve(Span<byte> destination)
            {
                var count = Math.Min(destination.Length, _released - _served);
                _data.AsSpan(_served, count).CopyTo(destination);
                _served += count;
                return count;
            }

            // Caller holds _gate; the caller disposes the returned registration after releasing it.
            private CancellationTokenRegistration EndPending()
            {
                var registration = _pendingRegistration;
                _pending = false;
                _pendingDestination = default;
                _pendingRegistration = default;
                _pendingSignal = NewSignal();
                return registration;
            }

            private static TaskCompletionSource<bool> NewSignal()
            {
                return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private sealed class CapturingHandler : IHttpHandler
        {
            internal IResponseBodySource Body { get; private set; }

            internal UHttpException Error { get; private set; }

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
                Error = error;
            }
        }
    }
}
