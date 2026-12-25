using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #911: the handshake and every async read and write reach the inner stream through its Memory overloads,
    /// so an inner stream that returns a pooled ValueTask (SocketChannelStream) is not wrapped in a Task per operation.
    /// </summary>
    [TestFixture]
    public class BouncyCastleInnerIoTests
    {
        private static readonly byte[] Payload = Encoding.ASCII.GetBytes("ping");

        [Test]
        public void AsyncIo_UsesOnlyTheMemoryOverloadsOfTheInnerStream()
        {
            BouncyCastleStreamHarness.RunWithServer(Echo, async (provider, port) =>
            {
                var inner = new OverloadCountingStream(await BouncyCastleLoopbackServer.ConnectAsync(port));
                using var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, inner);
                Assert.Greater(inner.MemoryReads, 0, "handshake reads");
                Assert.Greater(inner.MemoryWrites, 0, "handshake writes");

                await secure.WriteAsync(Payload, 0, Payload.Length, CancellationToken.None);
                var echo = new byte[Payload.Length];
                await BouncyCastleLoopbackServer.ReadExactAsync(secure, echo, echo.Length);

                CollectionAssert.AreEqual(Payload, echo);
                Assert.AreEqual(0, inner.ArrayCalls, "byte[] overload calls on the inner stream");
            });
        }

        private static void Echo(Stream stream)
        {
            var received = new byte[Payload.Length];
            BouncyCastleLoopbackServer.ReadExact(stream, received, received.Length);
            stream.Write(received, 0, received.Length);
            stream.Flush();
            BouncyCastleStreamHarness.Drain(stream);
        }

        private sealed class OverloadCountingStream : Stream
        {
            private readonly Stream _inner;
            private int _memoryReads;
            private int _memoryWrites;
            private int _arrayCalls;

            public OverloadCountingStream(Stream inner)
            {
                _inner = inner;
            }

            public int MemoryReads => Volatile.Read(ref _memoryReads);
            public int MemoryWrites => Volatile.Read(ref _memoryWrites);
            public int ArrayCalls => Volatile.Read(ref _arrayCalls);

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _memoryReads);
                return _inner.ReadAsync(buffer, cancellationToken);
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _memoryWrites);
                return _inner.WriteAsync(buffer, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _arrayCalls);
                return _inner.ReadAsync(buffer, offset, count, cancellationToken);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _arrayCalls);
                return _inner.WriteAsync(buffer, offset, count, cancellationToken);
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
