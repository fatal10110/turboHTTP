using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #1266: the size of one HTTP/1.1 body write. It is 256 KiB until
    /// <see cref="StreamingOptions.DefaultStreamingSendBufferBytes"/> is assigned; HTTP/2 and SslStream keep
    /// 32 KiB.
    /// </summary>
    [TestFixture]
    public sealed class Http11UploadWriteSizeTests
    {
        private const int DefaultWrite = 256 * 1024;
        private const int ConfiguredWrite = 48 * 1024;
        private const int BodyBytes = 2 * DefaultWrite + 1000;

        // "3FFF4\r\n" and "\r\n" around the most data a default chunk holds.
        private const int DefaultChunkData = DefaultWrite - 12;
        private const int DefaultChunkFraming = 9;

        // Guard only; it never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        [Test]
        public void KnownLengthStream_DefaultOptions_Writes256KiBAtATime()
        {
            var source = new PatternSource(BodyBytes);
            var sink = Send(source, BodyBytes, new StreamingOptions());

            CollectionAssert.AreEqual(new[] { DefaultWrite, DefaultWrite, 1000 }, sink.BodyWriteSizes);
            AssertPattern(sink.BodyBytes(), BodyBytes);
            Assert.AreEqual(1, source.Buffers.Count, "one send buffer per upload");
        }

        [Test]
        public void ChunkedStream_DefaultOptions_FillsWritesOf256KiB_FramingIncluded()
        {
            var source = new PatternSource(2 * DefaultChunkData);
            var sink = Send(source, contentLength: null, new StreamingOptions());

            const int fullChunk = DefaultChunkData + DefaultChunkFraming;
            CollectionAssert.AreEqual(new[] { fullChunk, fullChunk, "0\r\n\r\n".Length }, sink.BodyWriteSizes);
            Assert.AreEqual("3FFF4\r\n", Encoding.ASCII.GetString(sink.BodyBytes(), 0, 7));
            Assert.AreEqual(1, source.Buffers.Count, "one send buffer per upload");
            foreach (var buffer in source.Buffers)
                Assert.AreEqual(DefaultWrite, buffer.Length, "the framing must not push the rent into the next pool bucket");
        }

        [Test]
        public void BufferedBody_DefaultOptions_ChecksForAnEarlyResponseEvery256KiB()
        {
            var sink = SendBuffered(new StreamingOptions());

            CollectionAssert.AreEqual(new[] { DefaultWrite, DefaultWrite, 1000 }, sink.BodyWriteSizes);
            AssertPattern(sink.BodyBytes(), BodyBytes);
        }

        [Test]
        public void AssignedSendBuffer_IsObeyed_EvenWhenItIsTheDefaultOrCloned(
            [Values(ConfiguredWrite, 32 * 1024)] int configured,
            [Values] bool cloned)
        {
            var options = new StreamingOptions { DefaultStreamingSendBufferBytes = configured };
            if (cloned)
                options = options.Clone();

            AssertMostlyWritesOf(configured, Send(new PatternSource(BodyBytes), BodyBytes, options));
            AssertMostlyWritesOf(configured, SendBuffered(options));

            // The size line of a chunk, its CRLF and the CRLF after the data.
            int framing = configured.ToString("X").Length + 4;
            var chunked = Send(new PatternSource(2 * configured), contentLength: null, options);
            CollectionAssert.Contains(chunked.BodyWriteSizes, configured + framing);
            Assert.LessOrEqual(Max(chunked.BodyWriteSizes), configured + framing);
        }

        [Test]
        public void SlowSource_IsSentAsItArrives([Values] bool knownLength)
        {
            var source = new PatternSource(1000) { MostBytesPerRead = 100 };
            var sink = Send(source, knownLength ? 1000 : (long?)null, new StreamingOptions());

            // The first read leaves with the head; the last chunk of a chunked body is one more write.
            int framing = knownLength ? 0 : "64\r\n\r\n".Length;
            Assert.AreEqual(knownLength ? 9 : 10, sink.BodyWriteSizes.Count);
            for (int i = 0; i < 9; i++)
                Assert.AreEqual(100 + framing, sink.BodyWriteSizes[i], "write " + i);
        }

        [Test]
        public void KnownLengthStream_SendBufferIsNotLargerThanTheBodyNeeds()
        {
            var source = new PatternSource(5000);
            Send(source, contentLength: 5000, new StreamingOptions());

            Assert.AreEqual(1, source.Buffers.Count);
            foreach (var buffer in source.Buffers)
                Assert.LessOrEqual(buffer.Length, 8192, "rented for the Content-Length, not for a full write");
        }

        [Test]
        public void SslStream_DefaultWriteStays32KiB()
        {
            using var tls = new SslStream(new MemoryStream());

            Assert.AreEqual(32 * 1024, Http11RequestSerializer.GetDefaultWriteBytes(tls));
            Assert.AreEqual(DefaultWrite, Http11RequestSerializer.GetDefaultWriteBytes(Stream.Null));
        }

        [Test]
        public void DefaultOptions_Http2SendBufferStays32KiB()
        {
            var options = new StreamingOptions();
            var duplex = new TestDuplexStream();
            using var connection = new Http2Connection(duplex.ClientStream, new Http2Options(), options);

            Assert.AreEqual(32 * 1024, options.DefaultStreamingSendBufferBytes);
            Assert.AreEqual(32 * 1024, connection.StreamingSendBufferBytes);
        }

#if NETCOREAPP
        [Test]
        public void StreamedUpload_DefaultOptions_AllocatesNothingPerChunk([Values] bool knownLength)
        {
            var options = new StreamingOptions();
            long few = ThreadAllocations.PerRun(() => SendUnread(4, knownLength, options));
            long many = ThreadAllocations.PerRun(() => SendUnread(40, knownLength, options));

            TestContext.WriteLine("[#1266][Allocation] upload_4 bytes=" + few + " upload_40 bytes=" + many);
            Assert.AreEqual(0, many - few, "bytes 36 more chunks add");
        }

        private static void SendUnread(int chunks, bool knownLength, StreamingOptions options)
        {
            long length = (long)chunks * DefaultChunkData;
            using var request = Post().WithStreamBody(new UnwrittenSource(length), knownLength ? length : (long?)null);
            var send = Http11RequestSerializer.SerializeAsync(
                request, Stream.Null, CancellationToken.None, null, options);

            // Not an Assert: a constraint allocates.
            if (!send.IsCompletedSuccessfully)
                throw new InvalidOperationException("The source and Stream.Null complete synchronously.");
        }

        /// <summary>Reports reads without writing the buffer, so only the serializer's own work is measured.</summary>
        private sealed class UnwrittenSource : ReadOnlySource
        {
            private long _left;

            internal UnwrittenSource(long length)
            {
                _left = length;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int count = (int)Math.Min(_left, buffer.Length);
                _left -= count;
                return new ValueTask<int>(count);
            }
        }
#endif

        private static UHttpRequest Post() =>
            new UHttpRequest(HttpMethod.POST, new Uri("http://example.test/upload"));

        private static RecordingSink Send(PatternSource source, long? contentLength, StreamingOptions options)
        {
            var sink = new RecordingSink();
            using var request = Post().WithStreamBody(source, contentLength);
            AssertAsync.Run(
                () => Http11RequestSerializer.SerializeAsync(request, sink, CancellationToken.None, null, options),
                Guard);
            return sink;
        }

        /// <summary>Sends a byte[] body with the early-response check armed on a socket that receives nothing.</summary>
        private static RecordingSink SendBuffered(StreamingOptions options)
        {
            var body = new byte[BodyBytes];
            for (int i = 0; i < body.Length; i++)
                body[i] = PatternAt(i);

            var sink = new RecordingSink();
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var request = Post().WithBody(body);
            AssertAsync.Run(
                () => Http11RequestSerializer.SerializeAsync(
                    request, sink, CancellationToken.None, new Http11RequestWriteState(), options, socket),
                Guard);
            return sink;
        }

        private static void AssertMostlyWritesOf(int size, RecordingSink sink)
        {
            var sizes = sink.BodyWriteSizes;
            for (int i = 0; i < sizes.Count - 1; i++)
                Assert.AreEqual(size, sizes[i], "write " + i);
            Assert.LessOrEqual(sizes[sizes.Count - 1], size);
            Assert.GreaterOrEqual(sizes.Count, BodyBytes / size);
        }

        private static int Max(IReadOnlyList<int> values)
        {
            int max = 0;
            foreach (int value in values)
                max = Math.Max(max, value);
            return max;
        }

        private static byte PatternAt(long offset) => (byte)(offset * 31 + (offset >> 10));

        private static void AssertPattern(byte[] body, int length)
        {
            Assert.AreEqual(length, body.Length);
            for (int i = 0; i < body.Length; i++)
            {
                if (body[i] != PatternAt(i))
                    Assert.Fail("body byte " + i + " differs");
            }
        }

        private abstract class ReadOnlySource : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>A source that is always ready and remembers the arrays it was asked to fill.</summary>
        private sealed class PatternSource : ReadOnlySource
        {
            private readonly long _length;
            private long _position;

            internal PatternSource(long length)
            {
                _length = length;
            }

            internal int MostBytesPerRead { get; set; } = int.MaxValue;
            internal HashSet<byte[]> Buffers { get; } = new HashSet<byte[]>();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Assert.IsTrue(MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out ArraySegment<byte> segment));
                Buffers.Add(segment.Array);

                int count = (int)Math.Min(Math.Min(_length - _position, buffer.Length), MostBytesPerRead);
                var span = buffer.Span;
                for (int i = 0; i < count; i++)
                    span[i] = PatternAt(_position + i);
                _position += count;
                return new ValueTask<int>(count);
            }
        }

        /// <summary>Records the body writes: everything after the write that carries the head.</summary>
        private sealed class RecordingSink : Stream
        {
            private readonly MemoryStream _body = new MemoryStream();
            private bool _headSeen;

            internal List<int> BodyWriteSizes { get; } = new List<int>();

            internal byte[] BodyBytes() => _body.ToArray();

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_headSeen)
                {
                    BodyWriteSizes.Add(buffer.Length);
                    _body.Write(buffer.Span);
                }

                _headSeen = true;
                return default;
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                WriteAsync(new ReadOnlyMemory<byte>(buffer, offset, count), cancellationToken).AsTask();

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
