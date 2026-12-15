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
    /// Phase 22a.6 Step 1, decompression item 31 (#102): a streamed gzip body the caller abandons is not read
    /// to its trailer, so its CRC-32 is not validated and disposing it does not fail. Disposing hands the inner
    /// source its own dispose and reads nothing more (#777), so the dispose cannot reach the trailer at all. The
    /// same bytes read to the end do fail, which proves the payload's CRC is wrong.
    /// </summary>
    [TestFixture]
    public sealed class DecompressionEarlyDisposeTests
    {
        private static readonly byte[] s_payload = CreatePayload(256 * 1024);

        [Test]
        public void StreamingGzip_DisposedBeforeTheTrailer_SkipsCrcValidation()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new GzipTransport(CorruptCrc(Gzip(s_payload)));
                using var client = CreateClient(transport);

                var response = await client.Get("https://decomp.local/early").SendStreamingAsync();
                var buffer = new byte[1024];
                var read = await response.Body.ReadAsync(buffer, 0, buffer.Length);
                Assert.Greater(read, 0);
                CollectionAssert.AreEqual(new ArraySegment<byte>(s_payload, 0, read), new ArraySegment<byte>(buffer, 0, read));
                var readsBeforeDispose = transport.Body.ReadCount;

                // Must not throw, and must not read on: the trailer and its CRC are never reached.
                await response.DisposeAsync();

                Assert.AreEqual(readsBeforeDispose, transport.Body.ReadCount, "Disposing must not decode the rest.");
                Assert.AreEqual(1, transport.Body.DisposeCount, "Disposing delegates to the inner source.");
            });
        }

        [Test]
        public void StreamingGzip_ReadToTheEnd_FailsOnTheSameCorruptCrc()
        {
            AssertAsync.Run(async () =>
            {
                using var client = CreateClient(new GzipTransport(CorruptCrc(Gzip(s_payload))));

                await using var response = await client.Get("https://decomp.local/full").SendStreamingAsync();
                var buffer = new byte[16 * 1024];
                Exception failure = null;
                try
                {
                    while (await response.Body.ReadAsync(buffer, 0, buffer.Length) > 0)
                    {
                    }
                }
                catch (Exception e)
                {
                    failure = e;
                }

                Assert.IsNotNull(failure, "reading the whole body must validate the gzip trailer CRC");
            });
        }

        private static UHttpClient CreateClient(GzipTransport transport)
        {
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true,
                FollowRedirects = false,
                Interceptors = new List<IHttpInterceptor> { new DecompressionInterceptor() }
            });
        }

        private static byte[] CorruptCrc(byte[] gzip)
        {
            gzip[gzip.Length - 8] ^= 0xFF; // first byte of the CRC-32 in the gzip trailer (RFC 1952 Section 2.2)
            return gzip;
        }

        private static byte[] Gzip(byte[] payload)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write(payload, 0, payload.Length);
            return output.ToArray();
        }

        private static byte[] CreatePayload(int length)
        {
            var bytes = new byte[length];
            var random = new Random(22);
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i % 7 == 0 ? random.Next(256) : i * 31 % 251);
            return bytes;
        }

        private sealed class GzipTransport : IHttpTransport
        {
            private readonly byte[] _compressed;

            internal GzipTransport(byte[] compressed)
            {
                _compressed = compressed;
            }

            internal CountingBodySource Body { get; private set; }

            public Task DispatchAsync(UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Encoding", "gzip");
                headers.Set("Content-Length", _compressed.Length.ToString());
                var chunks = new List<ReadOnlyMemory<byte>>();
                for (var offset = 0; offset < _compressed.Length; offset += 512)
                    chunks.Add(new ReadOnlyMemory<byte>(_compressed, offset, Math.Min(512, _compressed.Length - offset)));
                Body = new CountingBodySource(new MockResponseBodySource(chunks, _compressed.Length, HttpHeaders.Empty));
                return handler.OnResponseStartAsync((int)HttpStatusCode.OK, headers, Body, context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        /// <summary>Forwards to the transport's body and counts the reads and disposals that reach it.</summary>
        private sealed class CountingBodySource : IResponseBodySource
        {
            private readonly IResponseBodySource _inner;
            private int _readCount;
            private int _disposeCount;

            internal CountingBodySource(IResponseBodySource inner)
            {
                _inner = inner;
            }

            internal int ReadCount => Volatile.Read(ref _readCount);

            internal int DisposeCount => Volatile.Read(ref _disposeCount);

            public long? Length => _inner.Length;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data) => _inner.TryGetBufferedData(out data);

            public bool TryDetachBufferedBody(out DetachedBufferedBody body) => _inner.TryDetachBufferedBody(out body);

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                Interlocked.Increment(ref _readCount);
                return _inner.ReadAsync(destination, ct);
            }

            public ValueTask DrainAsync(CancellationToken ct) => _inner.DrainAsync(ct);

            public void Abort() => _inner.Abort();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => _inner.GetTrailersAsync(ct);

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCount);
                return _inner.DisposeAsync();
            }
        }
    }
}
