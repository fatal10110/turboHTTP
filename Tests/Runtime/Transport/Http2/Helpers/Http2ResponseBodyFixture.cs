using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// One open HTTP/2 response body on a connection without a peer. The test plays the read loop
    /// (<see cref="Enqueue"/>, Complete, Fault) and the reader. The queue's segments come from
    /// <see cref="Segments"/>.
    /// </summary>
    internal sealed class Http2ResponseBodyFixture : IDisposable
    {
        private readonly UHttpRequest _request;
        private readonly Http2Connection _connection;
        private readonly Http2Stream _stream;

        internal Http2ResponseBodyFixture(
            int idleTimeoutMs = 0,
            bool createSource = true,
            TrackingArrayPool<Http2ResponseBodyChunk> segments = null)
        {
            Segments = segments ?? new TrackingArrayPool<Http2ResponseBodyChunk>();
            _request = new UHttpRequest(HttpMethod.GET, new Uri("https://body.local/h2"));
            _connection = new Http2Connection(
                Stream.Null,
                new Http2Options(),
                new StreamingOptions { StreamingResponseIdleTimeoutMs = idleTimeoutMs });
            var context = new RequestContext(_request);
            // The idle-read timeout applies to streamed responses only (#1227).
            context.SetState(TransportBehaviorFlags.StreamingResponseRequested, idleTimeoutMs > 0);
            _stream = new Http2Stream();
            _stream.Initialize(1, _request, NoOpHttpHandler.Instance, context, 65535, 65535, _connection);
            if (createSource)
                CreateSource(Segments);
        }

        internal TrackingArrayPool<Http2ResponseBodyChunk> Segments { get; }

        internal Http2ResponseBodySource Source { get; private set; }

        internal void CreateSource(TrackingArrayPool<Http2ResponseBodyChunk> segments) =>
            Source = new Http2ResponseBodySource(_connection, _stream, null, completed: false, segments);

        internal void Enqueue(params byte[] payload) =>
            Assert.AreEqual(
                Http2ResponseBodyEnqueueResult.Accepted,
                Source.TryEnqueueData(payload, 0, payload.Length, flowControlledLength: 0));

        /// <summary>The step of a read that waits for the next chunk (#722).</summary>
        internal ValueTask<SingleReaderChannel<Http2ResponseBodyChunk>.ReadResult> ReadNextChunkAsync() =>
            _stream.Body.ReadNextChunkAsync(CancellationToken.None);

        /// <summary>Queues DATA payloads too large to coalesce: one queue slot each.</summary>
        internal void EnqueueChunks(int count)
        {
            for (var i = 0; i < count; i++)
                Enqueue(new byte[Http2ResponseBodySource.SmallDataFrameBytes]);
        }

        public void Dispose()
        {
            AssertAsync.Wait(Source.DisposeAsync().AsTask());
            _request.Dispose();
            _connection.Dispose();
        }
    }
}
