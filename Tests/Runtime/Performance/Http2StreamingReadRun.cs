using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// One HTTP/2 streamed response body with every DATA payload already queued, so each
    /// <see cref="Read"/> completes synchronously on the calling thread. With trailers the body ends as a
    /// response with a trailing HEADERS section does (RFC 9113 section 8.1). Engine-free: the Unity gates
    /// (<c>StreamingAllocationGateTests</c>) and the .NET harness (<c>Http2StreamingReadAllocationTests</c>)
    /// share it.
    /// </summary>
    internal sealed class Http2StreamingReadRun : IDisposable
    {
        internal const int ChunkBytes = 1024;
        internal const int ChunkCount = 512;

        private const int StreamId = 1;
        private const int InitialWindowBytes = 65535;

        private const string TrailerName = "x-phase22a-checksum";
        private const string TrailerValue = "c0ffee";

        private static readonly byte[] s_chunk = CreateChunk();

        private readonly bool _withTrailers;
        private readonly UHttpRequest _request;
        private readonly Http2Connection _connection;
        private readonly ConcurrentDictionary<int, Http2Stream> _activeStreams;
        private readonly Http2Stream _stream;
        private readonly Http2ResponseBodySource _source;

        internal Http2StreamingReadRun(bool withTrailers)
        {
            _withTrailers = withTrailers;
            _request = new UHttpRequest(HttpMethod.GET, new Uri("https://phase22a.local/http2"));
            _connection = new Http2Connection(
                Stream.Null,
                new Http2Options(),
                new StreamingOptions { DefaultHttp2PerStreamReceiveBufferBytes = ChunkBytes * ChunkCount });
            _stream = new Http2Stream();
            _stream.Initialize(
                StreamId,
                _request,
                NoOpHttpHandler.Instance,
                new RequestContext(_request),
                InitialWindowBytes,
                InitialWindowBytes,
                _connection);

            // Active, as a stream that still receives DATA: its reads return flow-control credit (#725).
            var field = typeof(Http2Connection).GetField("_activeStreams", BindingFlags.Instance | BindingFlags.NonPublic) ??
                throw new InvalidOperationException("Http2Connection._activeStreams was not found.");
            _activeStreams = (ConcurrentDictionary<int, Http2Stream>)field.GetValue(_connection);
            _activeStreams[StreamId] = _stream;

            // No declared length with trailers: such a response is typically framed by END_STREAM alone.
            _source = new Http2ResponseBodySource(
                _connection,
                _stream,
                withTrailers ? (long?)null : ChunkBytes * (long)ChunkCount,
                completed: false);
            for (var i = 0; i < ChunkCount; i++)
            {
                Assert.AreEqual(
                    Http2ResponseBodyEnqueueResult.Accepted,
                    _source.TryEnqueueData(s_chunk, 0, s_chunk.Length, flowControlledLength: s_chunk.Length));
            }

            if (withTrailers)
            {
                // Http2Stream's order for a trailing HEADERS frame with END_STREAM: trailers, then completion.
                var trailers = new HttpHeaders();
                trailers.Set(TrailerName, TrailerValue);
                _source.SetTrailers(trailers);
            }

            _source.Complete();
        }

        /// <summary>Stream credit the reads advertised with WINDOW_UPDATE frames.</summary>
        internal int AdvertisedCreditBytes => _stream.RecvWindowSize - InitialWindowBytes;

        /// <summary>One body read: the bytes read, 0 at the end of the body.</summary>
        internal int Read(Memory<byte> buffer) =>
            _source.ReadAsync(buffer, CancellationToken.None).GetAwaiter().GetResult(); // blocking-ok: measured read

        public void Dispose()
        {
            try
            {
                if (_withTrailers)
                {
                    var received = AssertAsync.Wait(_source.GetTrailersAsync(CancellationToken.None).AsTask());
                    Assert.AreEqual(TrailerValue, received.Get(TrailerName), "the trailers must reach the reader");
                }

                AssertAsync.Wait(_source.DisposeAsync().AsTask());
            }
            finally
            {
                _activeStreams.TryRemove(StreamId, out _);
                _request.Dispose();
                _connection.Dispose();
            }
        }

        private static byte[] CreateChunk()
        {
            var chunk = new byte[ChunkBytes];
            for (var i = 0; i < chunk.Length; i++)
                chunk[i] = (byte)('a' + (i % 26));
            return chunk;
        }
    }
}
