using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #641: the dispose drain of a keep-alive chunked body drains only what is already available and
    /// stops as soon as a read would wait for the peer. An idle server-sent-events or long-poll body is
    /// closed at once instead of holding its connection (and the caller) for the 2 s drain timeout; a
    /// body whose last chunk is already buffered is still drained to the end and its connection reused
    /// (RFC 9112 Section 7.1 chunked framing, Section 9.3 reuse after a complete message).
    /// </summary>
    [TestFixture]
    public sealed class Http11IdleChunkedDisposeTests
    {
        [Test]
        public void DisposeAsync_OfAnIdleChunkedBody_ClosesAtOnce_WithoutWaitingForThePeer()
        {
            AssertAsync.Run(async () =>
            {
                // One chunk arrived, then the server goes quiet with the connection open.
                var stream = new IdleAfterStream("5\r\nhello\r\n");
                var (source, settled) = CreateChunkedSource(stream);

                var dispose = source.DisposeAsync();

                // The old drain waited for the next chunk under the 2 s timer: nothing completed here.
                Assert.IsTrue(dispose.IsCompleted, "DisposeAsync of an idle chunked body waited for the peer");
                await dispose;
                Assert.IsTrue(settled.Task.IsCompleted, "the connection was not settled by the dispose");
                Assert.IsFalse(await settled.Task, "an incomplete chunked body handed its connection back for reuse");
                Assert.IsTrue(stream.PendingReadStarted, "the drain did not consume the available chunk before stopping");
                Assert.IsFalse(stream.PendingReadCancelled, "the drain stopped on a timer instead of at the pending read");
                AssertAsync.ThrowsAsync<ObjectDisposedException>(async () => await source.ReadAsync(new byte[1], CancellationToken.None));
            });
        }

        [Test]
        public void DisposeAsync_OfAChunkedBodyWithItsLastChunkBuffered_DrainsIt_AndReusesTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                var stream = new IdleAfterStream("5\r\nhello\r\n0\r\n\r\n");
                var (source, settled) = CreateChunkedSource(stream);

                var dispose = source.DisposeAsync();

                Assert.IsTrue(dispose.IsCompleted, "the drain of an available last chunk waited");
                await dispose;
                Assert.IsTrue(await settled.Task, "a fully available chunked body did not hand its connection back");
                Assert.IsFalse(stream.PendingReadStarted, "the drain read past the end of the message");
            });
        }

        [Test]
        public void DisposeAsync_WhenTheLastChunkIsInTheSocket_AwaitsTheReadThatDoesNotComplete_AtOnce_AndReuses()
        {
            // Mono's socket streams may complete a read asynchronously even when the kernel holds the bytes:
            // such a read needs no peer (Socket.Available), so the drain awaits it instead of closing.
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                    using var server = await listener.AcceptSocketAsync();
                    server.Send(Encoding.ASCII.GetBytes("0\r\n\r\n"));
                    Assert.IsTrue(socket.Poll(10_000_000, SelectMode.SelectRead), "the last chunk never reached the client socket");
                    Assert.That(socket.Available, Is.GreaterThan(0));

                    using var pool = new TcpConnectionPool();
                    int pooled = 0;
                    pool.IdleEnqueueHook = _ => Interlocked.Increment(ref pooled);
                    var stream = new HeldReadStream(new NetworkStream(socket, ownsSocket: true));
                    var lease = new ConnectionLease(pool, new SemaphoreSlim(0, 1), new PooledConnection(socket, stream, "drain.local", 80, false));
                    var head = CreateChunkedHead(stream);
                    var source = new Http11ResponseBodySource(head, lease, CancellationToken.None, TimeSpan.FromSeconds(60));
                    head.Dispose();

                    var dispose = source.DisposeAsync();

                    Assert.IsTrue(stream.ReadHeld, "the drain did not read the socket");
                    Assert.IsFalse(dispose.IsCompleted, "the drain closed a body whose last chunk was in the socket");
                    stream.ReleaseHeldRead();
                    await dispose;

                    Assert.AreEqual(1, Volatile.Read(ref pooled), "the drained connection was not returned to the pool");
                    Assert.AreSame(HttpHeaders.Empty, await source.GetTrailersAsync(CancellationToken.None));
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        private static ParsedResponseHead CreateChunkedHead(Stream stream)
        {
            var reader = new Http11ResponseParser.BufferedStreamReader(stream);
            reader.MarkHeadComplete();
            return new ParsedResponseHead(reader)
            {
                StatusCode = HttpStatusCode.OK,
                Headers = HttpHeaders.Empty,
                KeepAlive = true,
                BodyKind = Http11ResponseBodyKind.Chunked
            };
        }

        private static (Http11ResponseBodySource, TaskCompletionSource<bool>) CreateChunkedSource(Stream stream)
        {
            var head = CreateChunkedHead(stream);
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = new Http11ResponseBodySource(
                head,
                static (state, reusable) => ((TaskCompletionSource<bool>)state).TrySetResult(reusable),
                settled,
                CancellationToken.None,
                TimeSpan.FromSeconds(60));
            head.Dispose();
            return (source, settled);
        }

        /// <summary>
        /// Holds its first read pending until <see cref="ReleaseHeldRead"/>, which then reads the socket
        /// synchronously: a read whose bytes are already in the kernel but that completes asynchronously.
        /// </summary>
        private sealed class HeldReadStream : Stream
        {
            private readonly NetworkStream _inner;
            private readonly TaskCompletionSource<int> _held =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            private byte[] _buffer;
            private int _offset;
            private int _count;
            private int _reads;

            internal HeldReadStream(NetworkStream inner)
            {
                _inner = inner;
            }

            internal bool ReadHeld => Volatile.Read(ref _reads) > 0;

            internal void ReleaseHeldRead()
            {
                try
                {
                    _held.TrySetResult(_inner.Read(_buffer, _offset, _count));
                }
                catch (Exception ex)
                {
                    _held.TrySetException(ex);
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref _reads) > 1)
                    return _inner.ReadAsync(buffer, offset, count, cancellationToken);

                _buffer = buffer;
                _offset = offset;
                _count = count;
                return _held.Task;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new IOException("synchronous read not expected");
            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// Returns <c>wire</c> on the first read, synchronously, then pends every later read like an idle
        /// peer that keeps the connection open: until its token is cancelled, else forever.
        /// </summary>
        private sealed class IdleAfterStream : Stream
        {
            private byte[] _wire;
            private int _pendingReadStarted;
            private int _pendingReadCancelled;

            internal IdleAfterStream(string wire)
            {
                _wire = Encoding.ASCII.GetBytes(wire);
            }

            internal bool PendingReadStarted => Volatile.Read(ref _pendingReadStarted) != 0;
            internal bool PendingReadCancelled => Volatile.Read(ref _pendingReadCancelled) != 0;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                var wire = Interlocked.Exchange(ref _wire, null);
                if (wire != null)
                {
                    if (wire.Length > count)
                        throw new InvalidOperationException("the test wire must fit one read");
                    Buffer.BlockCopy(wire, 0, buffer, offset, wire.Length);
                    return Task.FromResult(wire.Length);
                }

                Interlocked.Exchange(ref _pendingReadStarted, 1);
                var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (cancellationToken.CanBeCanceled)
                {
                    cancellationToken.Register(() =>
                    {
                        Interlocked.Exchange(ref _pendingReadCancelled, 1);
                        pending.TrySetCanceled(cancellationToken);
                    });
                }

                return pending.Task;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException("the body reader reads through its own byte[] buffers");
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new IOException("synchronous read not expected");
            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
