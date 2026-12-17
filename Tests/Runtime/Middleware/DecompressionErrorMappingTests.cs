using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Decode failures carry the error type Core uses for the same class (#781, #780): truncated or corrupt
    /// content is a retryable <see cref="UHttpErrorType.NetworkError"/>, a size limit is a non-retryable
    /// <see cref="UHttpErrorType.LimitExceeded"/>. Raw DEFLATE cut before its final block fails (#790); an empty
    /// body of unknown length and bounded bytes after the wire layer's last gzip member decode (#789); an abort
    /// or dispose during a read never releases the decoder under that read (#776).
    /// </summary>
    [TestFixture]
    public sealed class DecompressionErrorMappingTests
    {
        private const long DefaultLimit = 1024 * 1024;

        private static readonly byte[] s_payload = CreatePayload(48 * 1024, mask: 0x3F);

        // ---- #781: truncated or corrupt coded content is NetworkError, retryable like a cut identity body ----

        [TestCase(true)]
        [TestCase(false)]
        public void TruncatedGzip_IsRetryableNetworkError(bool buffered)
        {
            var wire = Gzip(s_payload);
            AssertFailure("gzip", Cut(wire, wire.Length / 2), buffered, UHttpErrorType.NetworkError, retryable: true);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void GzipWithWrongCrc_IsNetworkError(bool buffered)
        {
            var wire = Gzip(s_payload);
            wire[wire.Length - 8] ^= 0xFF;
            AssertFailure("gzip", wire, buffered, UHttpErrorType.NetworkError, retryable: true);
        }

        [Test]
        public void ChainOverTheCodingCap_IsNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                var codings = string.Join(", ", RepeatGzip(DecompressionHandler.MaxContentCodings + 1));
                var capture = await StartAsync(codings, Streaming(Gzip(s_payload), length: null), DefaultLimit)
                    .ConfigureAwait(false);

                AssertError(capture.Error, UHttpErrorType.NetworkError, retryable: true);
            });
        }

        // ---- #780: every size limit of the decoder is LimitExceeded, like Core's buffered-body cap ----

        [TestCase(true)]
        [TestCase(false)]
        public void DecodedSizeOverTheLimit_IsLimitExceeded(bool buffered)
        {
            AssertFailure("gzip", Gzip(s_payload), buffered, UHttpErrorType.LimitExceeded, retryable: false, limit: 1024);
        }

        [Test]
        public void DeclaredCompressedLengthOverTheLimit_IsLimitExceeded()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(s_payload);
                var capture = await StartAsync("gzip", Streaming(wire, length: wire.Length), wire.Length - 1)
                    .ConfigureAwait(false);

                AssertError(capture.Error, UHttpErrorType.LimitExceeded, retryable: false);
            });
        }

        [Test]
        public void CompressedInputOfUnknownLengthOverTheLimit_IsLimitExceeded()
        {
            AssertAsync.Run(async () =>
            {
                // Incompressible bytes: the wire is a little larger than the decoded body, so only the compressed
                // input budget (not the decoded-size limit) can stop it.
                var payload = CreatePayload(4096, mask: 0xFF);
                var wire = Gzip(payload);
                Assert.Greater(wire.Length, payload.Length + 4);
                var failure = await ReadStreamingFailureAsync("gzip", wire, payload.Length + 4).ConfigureAwait(false);

                AssertError(failure, UHttpErrorType.LimitExceeded, retryable: false);
                StringAssert.Contains("Compressed response body", failure.InnerException?.Message ?? string.Empty);
            });
        }

        // ---- #790: raw DEFLATE that ends before its final block is truncated, not a clean end ----

        [TestCase(true, 3)]
        [TestCase(false, 3)]
        [TestCase(true, 2)]
        [TestCase(false, 2)]
        public void RawDeflateCutBeforeTheFinalBlock_Fails(bool buffered, int divisor)
        {
            var wire = RawDeflate(s_payload);
            var failure = AssertFailure(
                "deflate",
                Cut(wire, wire.Length / divisor),
                buffered,
                UHttpErrorType.NetworkError,
                retryable: true);
            StringAssert.Contains("truncated", failure.Message);
        }

        [TestCase(100)]
        [TestCase(90)]
        [TestCase(50)]
        [TestCase(10)]
        public void RawDeflateLayer_CutBeforeTheFinalBlock_ThrowsInvalidData(int keepPercent)
        {
            // 100 percent is the complete body: it must still decode exactly.
            var wire = RawDeflate(s_payload);
            var cut = Cut(wire, wire.Length * keepPercent / 100);
            using var layer = new InflateLayerStream(new MemoryStream(cut), leaveOpen: false, gzip: false);
            using var output = new MemoryStream();
            if (keepPercent == 100)
            {
                layer.CopyTo(output);
                CollectionAssert.AreEqual(s_payload, output.ToArray());
                return;
            }

            var ex = Assert.Throws<InvalidDataException>(() => layer.CopyTo(output));
            StringAssert.Contains("truncated", ex.Message);
        }

        [TestCase(true, 0)]
        [TestCase(false, 0)]
        [TestCase(true, 100)]
        [TestCase(false, 100)]
        public void CompleteRawDeflate_WithBoundedTrailingBytes_Decodes(bool buffered, int trailingBytes)
        {
            AssertDecodes("deflate", Concat(RawDeflate(s_payload), new byte[trailingBytes]), s_payload, buffered);
        }

        // ---- #789: empty body of unknown length; bounded bytes after the wire layer's last gzip member ----

        [TestCase("gzip")]
        [TestCase("deflate")]
        public void StreamingEmptyBodyOfUnknownLength_IsEmpty(string coding)
        {
            AssertDecodes(coding, Array.Empty<byte>(), Array.Empty<byte>(), buffered: false);
        }

        [Test]
        public void StreamingGzipEndingInsideTheFirstHeader_Fails()
        {
            AssertFailure("gzip", new byte[] { 0x1F }, buffered: false, UHttpErrorType.NetworkError, retryable: true);
        }

        [TestCase(true, 1)]
        [TestCase(false, 1)]
        [TestCase(true, 3)]
        [TestCase(false, 3)]
        [TestCase(false, InflateLayerStream.MaxBytesAfterRawEnd)]
        public void GzipWithTrailingBytesOnTheWire_Decodes(bool buffered, int trailingBytes)
        {
            var trailing = new byte[trailingBytes];
            for (var i = 0; i < trailing.Length; i++)
                trailing[i] = (byte)(i + 1);

            AssertDecodes("gzip", Concat(Gzip(s_payload), trailing), s_payload, buffered);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void GzipWithTrailingBytesPastTheBound_Fails(bool buffered)
        {
            AssertFailure(
                "gzip",
                Concat(Gzip(s_payload), new byte[InflateLayerStream.MaxBytesAfterRawEnd + 1]),
                buffered,
                UHttpErrorType.NetworkError,
                retryable: true);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void GzipWithWrongCrcAndTrailingBytes_Fails(bool buffered)
        {
            var member = Gzip(s_payload);
            member[member.Length - 8] ^= 0xFF;
            AssertFailure("gzip", Concat(member, new byte[] { 1, 2, 3 }), buffered, UHttpErrorType.NetworkError, retryable: true);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void InnerGzipLayerWithTrailingBytes_Fails(bool buffered)
        {
            // "gzip, gzip": the inner layer reads the outer layer's output, which carries no padding.
            var inner = Concat(Gzip(s_payload), new byte[] { 1, 2, 3 });
            AssertFailure("gzip, gzip", Gzip(inner), buffered, UHttpErrorType.NetworkError, retryable: true);
        }

        // ---- #776: the decoder chain is released by its owner, never under a read in flight ----

        [Test]
        public void AbortDuringAHeldRead_LeavesTheDecoderToTheRead()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(s_payload);
                var source = new HeldBodySource(Cut(wire, 2048));
                var capture = await StartAsync("gzip", source, DefaultLimit).ConfigureAwait(false);
                var body = (DecompressionHandler.DecompressionBodySource)capture.Body;
                var pending = await ReadUntilHeldAsync(body, source).ConfigureAwait(false);

                body.Abort();

                Assert.AreEqual(1, source.AbortCount, "Abort reaches the inner source at once.");
                Assert.IsFalse(body.DecoderReleased, "The read in flight owns the decoder chain.");

                // The held read completes after the abort (a transport that ends it late): the read decodes on a live
                // inflater, then ends with an exception and releases the chain on its way out.
                source.Release(wire, 2048);
                var ex = await CatchAsync(pending).ConfigureAwait(false);
                Assert.IsInstanceOf<ObjectDisposedException>(ex, ex?.ToString());
                Assert.IsTrue(body.DecoderReleased, "The read releases the decoder chain when it unwinds.");
            });
        }

        [Test]
        public void DisposeDuringAHeldRead_LeavesTheDecoderToTheRead()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(s_payload);
                var source = new HeldBodySource(Cut(wire, 2048));
                var capture = await StartAsync("gzip", source, DefaultLimit).ConfigureAwait(false);
                var body = (DecompressionHandler.DecompressionBodySource)capture.Body;
                var pending = await ReadUntilHeldAsync(body, source).ConfigureAwait(false);

                await body.DisposeAsync().ConfigureAwait(false);

                Assert.AreEqual(1, source.DisposeCount);
                Assert.IsFalse(body.DecoderReleased, "The read in flight owns the decoder chain.");

                source.Release(wire, 2048);
                var ex = await CatchAsync(pending).ConfigureAwait(false);
                Assert.IsInstanceOf<ObjectDisposedException>(ex, ex?.ToString());
                Assert.IsTrue(body.DecoderReleased);
            });
        }

        [Test]
        public void AbortWithoutARead_ReleasesTheDecoder()
        {
            AssertAsync.Run(async () =>
            {
                var wire = Gzip(s_payload);
                var source = new HeldBodySource(Cut(wire, 2048));
                var capture = await StartAsync("gzip", source, DefaultLimit).ConfigureAwait(false);
                var body = (DecompressionHandler.DecompressionBodySource)capture.Body;
                var buffer = new byte[1024];
                Assert.Greater(await body.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false), 0);

                body.Abort();

                Assert.IsTrue(body.DecoderReleased);
                Assert.AreEqual(1, source.AbortCount);
                var ex = await CatchAsync(body.ReadAsync(buffer, CancellationToken.None).AsTask()).ConfigureAwait(false);
                Assert.IsInstanceOf<ObjectDisposedException>(ex, ex?.ToString());
            });
        }

        // ---- helpers ----

        private static UHttpException AssertFailure(
            string coding,
            byte[] wire,
            bool buffered,
            UHttpErrorType type,
            bool retryable,
            long limit = DefaultLimit)
        {
            UHttpException failure = null;
            AssertAsync.Run(async () =>
            {
                if (buffered)
                {
                    var capture = await StartAsync(coding, new MockResponseBodySource(wire), limit).ConfigureAwait(false);
                    failure = capture.Error;
                }
                else
                {
                    failure = await ReadStreamingFailureAsync(coding, wire, limit).ConfigureAwait(false);
                }
            });

            AssertError(failure, type, retryable);
            return failure;
        }

        private static void AssertError(UHttpException failure, UHttpErrorType type, bool retryable)
        {
            Assert.IsNotNull(failure, "Expected the response to fail.");
            Assert.AreEqual(type, failure.HttpError.Type, failure.ToString());
            Assert.AreEqual(retryable, failure.HttpError.IsRetryable(), failure.ToString());
        }

        private static void AssertDecodes(string coding, byte[] wire, byte[] expected, bool buffered)
        {
            AssertAsync.Run(async () =>
            {
                var source = buffered
                    ? new MockResponseBodySource(wire)
                    : Streaming(wire, length: null);
                var capture = await StartAsync(coding, source, DefaultLimit).ConfigureAwait(false);
                Assert.IsNull(capture.Error, capture.Error?.ToString());
                Assert.IsNotNull(capture.Body);

                using var output = new MemoryStream();
                var buffer = new byte[4096];
                try
                {
                    while (true)
                    {
                        var read = await capture.Body.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                        if (read == 0)
                            break;

                        output.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    await capture.Body.DisposeAsync().ConfigureAwait(false);
                }

                CollectionAssert.AreEqual(expected, output.ToArray());
            });
        }

        private static async Task<UHttpException> ReadStreamingFailureAsync(string coding, byte[] wire, long limit)
        {
            var capture = await StartAsync(coding, Streaming(wire, length: null), limit).ConfigureAwait(false);
            if (capture.Error != null)
                return capture.Error;

            var buffer = new byte[4096];
            try
            {
                while (await capture.Body.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) != 0)
                {
                }
            }
            catch (UHttpException ex)
            {
                return ex;
            }
            finally
            {
                await capture.Body.DisposeAsync().ConfigureAwait(false);
            }

            return null;
        }

        private static async Task<Task<int>> ReadUntilHeldAsync(IResponseBodySource body, HeldBodySource source)
        {
            var buffer = new byte[4096];
            while (true)
            {
                var pending = body.ReadAsync(buffer, CancellationToken.None).AsTask();
                var first = await Task.WhenAny(pending, source.ReadHeld.Task).ConfigureAwait(false);
                if (ReferenceEquals(first, source.ReadHeld.Task))
                    return pending;

                Assert.Greater(await pending.ConfigureAwait(false), 0, "The prefix must not end the body.");
            }
        }

        private static async Task<Exception> CatchAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static async Task<CapturingHandler> StartAsync(string coding, IResponseBodySource source, long limit)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/coded"));
            var context = new RequestContext(request);
            var capture = new CapturingHandler();
            var handler = new DecompressionHandler(capture, limit, CancellationToken.None);
            var headers = new HttpHeaders();
            headers.Set("Content-Encoding", coding);
            handler.OnRequestStart(request, context);
            await handler.OnResponseStartAsync((int)HttpStatusCode.OK, headers, source, context).ConfigureAwait(false);
            return capture;
        }

        private static IResponseBodySource Streaming(byte[] wire, long? length)
        {
            var chunks = new List<ReadOnlyMemory<byte>>();
            for (var offset = 0; offset < wire.Length; offset += 1024)
                chunks.Add(new ReadOnlyMemory<byte>(wire, offset, Math.Min(1024, wire.Length - offset)));

            var source = new MockResponseBodySource(chunks, length, HttpHeaders.Empty, exposeBufferedData: false);
            return length.HasValue ? (IResponseBodySource)source : new UnknownLengthBodySource(source);
        }

        private static IEnumerable<string> RepeatGzip(int count)
        {
            for (var i = 0; i < count; i++)
                yield return "gzip";
        }

        private static byte[] CreatePayload(int length, int mask)
        {
            var bytes = new byte[length];
            uint state = 2463534242u;
            for (var i = 0; i < bytes.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                bytes[i] = (byte)(state & mask);
            }

            return bytes;
        }

        private static byte[] Gzip(byte[] input)
        {
            using var stream = new MemoryStream();
            using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(input, 0, input.Length);

            return stream.ToArray();
        }

        private static byte[] RawDeflate(byte[] input)
        {
            using var stream = new MemoryStream();
            using (var deflate = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(input, 0, input.Length);

            return stream.ToArray();
        }

        private static byte[] Cut(byte[] bytes, int length)
        {
            var cut = new byte[length];
            Buffer.BlockCopy(bytes, 0, cut, 0, length);
            return cut;
        }

        private static byte[] Concat(byte[] first, byte[] second)
        {
            var result = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, result, 0, first.Length);
            Buffer.BlockCopy(second, 0, result, first.Length, second.Length);
            return result;
        }

        /// <summary>
        /// A body of unknown length that serves a prefix, then holds the next read until the test releases it.
        /// Abort and dispose only count: the held read ends when the test says so, like a transport that ends a
        /// pending read late.
        /// </summary>
        private sealed class HeldBodySource : IResponseBodySource
        {
            private readonly byte[] _prefix;
            private int _served;
            private TaskCompletionSource<int> _held;
            private Memory<byte> _heldDestination;
            private int _abortCount;
            private int _disposeCount;

            internal HeldBodySource(byte[] prefix)
            {
                _prefix = prefix;
            }

            internal TaskCompletionSource<bool> ReadHeld { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal int AbortCount => Volatile.Read(ref _abortCount);

            internal int DisposeCount => Volatile.Read(ref _disposeCount);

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

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (_served < _prefix.Length)
                {
                    var count = Math.Min(destination.Length, _prefix.Length - _served);
                    _prefix.AsSpan(_served, count).CopyTo(destination.Span);
                    _served += count;
                    return new ValueTask<int>(count);
                }

                _heldDestination = destination;
                _held = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                ReadHeld.TrySetResult(true);
                return new ValueTask<int>(_held.Task);
            }

            /// <summary>Completes the held read with the bytes of <paramref name="wire"/> from <paramref name="offset"/>.</summary>
            internal void Release(byte[] wire, int offset)
            {
                var count = Math.Min(_heldDestination.Length, wire.Length - offset);
                wire.AsSpan(offset, count).CopyTo(_heldDestination.Span);
                _held.TrySetResult(count);
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort() => Interlocked.Increment(ref _abortCount);

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCount);
                return default;
            }
        }

        /// <summary>The mock reports the sum of its chunks as Length; this view hides it (no Content-Length).</summary>
        private sealed class UnknownLengthBodySource : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;

            internal UnknownLengthBodySource(IResponseBodySource inner)
            {
                _inner = inner;
            }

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

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => _inner.ReadAsync(destination, ct);

            public ValueTask DrainAsync(CancellationToken ct) => _inner.DrainAsync(ct);

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync() => _inner.DisposeAsync();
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
