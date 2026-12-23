using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1119: bytes that arrive behind the 101 response are read first, then the connection reads the transport's stream
    /// itself, and the wrapper that held them adds nothing to a read.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketPrefetchedStreamTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/prefetched");

        [Test]
        public void ReadAsync_ServesThePrefetchedBytes_ThenReturnsTheInnerTask()
        {
            AssertAsync.Run(async () =>
            {
                var inner = new CachedReadStream();
                using var stream = Wrap(inner, new byte[] { 1, 2, 3 });
                var buffer = new byte[8];

                Assert.AreEqual(2, await stream.ReadAsync(buffer, 1, 2, CancellationToken.None));
                Assert.AreEqual(1, await stream.ReadAsync(buffer, 3, 5, CancellationToken.None));
                CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 3, 0, 0, 0, 0 }, buffer);
                Assert.AreEqual(0, inner.Reads, "inner reads before the prefetched bytes are used up");

                Assert.AreSame(inner.Result, stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None));
                Assert.AreEqual(1, inner.Reads);
            });
        }

#if NETCOREAPP
        [Test]
        public void ReadAsync_BehindThePrefetchedBytes_AllocatesNothingOfItsOwn([Values] bool pending)
        {
            AssertAsync.Run(async () =>
            {
                var inner = new CachedReadStream(pending);
                using var stream = Wrap(inner, new byte[] { 1 });
                var buffer = new byte[8];
                await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);

                long bytes = ThreadAllocations.PerRun(
                    () => GC.KeepAlive(stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None)));

                TestContext.WriteLine($"[#1119] read behind the prefetched bytes (pending: {pending}): {bytes} heap bytes");
                Assert.AreEqual(0, bytes, "heap bytes per read beyond the inner stream's");
            });
        }
#endif

        // One whole message, and a message whose second half comes from the transport.
        [TestCase(7)]
        [TestCase(4)]
        public void Connection_ReadsTheTransportStreamItself_OnceThePrefetchedBytesAreUsedUp(int bytesBehindThe101)
        {
            AssertAsync.Run(async () =>
            {
                var frame = new byte[] { 0x82, 5, 10, 11, 12, 13, 14 };
                TailStream transport = null;
                using var peer = new InMemoryWebSocketPeer(
                    inner => transport = new TailStream(inner, frame.AsSpan(0, bytesBehindThe101).ToArray()));
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(
                        TestUri, peer, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);
                    if (bytesBehindThe101 < frame.Length)
                        await peer.SendRawAsync(frame.AsSpan(bytesBehindThe101).ToArray());

                    using (var message = await connection.ReceiveAsync(CancellationToken.None))
                        CollectionAssert.AreEqual(new byte[] { 10, 11, 12, 13, 14 }, message.Data.ToArray());

                    // The read of the next message starts on the transport's own stream.
                    transport.OnRead = () => CurrentStream(connection);
                    await peer.SendFrameAsync(WebSocketOpcode.Binary, new byte[] { 1 }, fin: true);
                    await peer.SendFrameAsync(WebSocketOpcode.Binary, new byte[] { 2 }, fin: true);
                    for (byte i = 1; i <= 2; i++)
                    {
                        using var message = await connection.ReceiveAsync(CancellationToken.None);
                        CollectionAssert.AreEqual(new[] { i }, message.Data.ToArray());
                    }

                    Assert.AreSame(transport, transport.SeenOnRead, "the stream the connection reads");

                    await connection.SendBinaryAsync(new byte[] { 3 }, CancellationToken.None);
                    var sent = await peer.ReadFrameAsync(TimeSpan.FromSeconds(20));
                    CollectionAssert.AreEqual(new byte[] { 3 }, sent.Payload);
                }
                finally
                {
                    await connection.DisposeAsync();
                }

                Assert.IsTrue(transport.IsDisposed, "the connection still owns the transport's stream");
            });
        }

        private static object CurrentStream(WebSocketConnection connection) =>
            typeof(WebSocketConnection).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(connection);

        private static Stream Wrap(Stream inner, byte[] prefetched)
        {
            var type = typeof(WebSocketConnection).GetNestedType("PrefetchedStream", BindingFlags.NonPublic);
            return (Stream)Activator.CreateInstance(type, new object[] { inner, prefetched });
        }

        /// <summary>Answers every read with the same task, so it allocates nothing.</summary>
        private sealed class CachedReadStream : DelegatingClientStream
        {
            public CachedReadStream(bool pending = false)
                : base(new MemoryStream())
            {
                // Not a small result: .NET hands out one shared task for those, whoever completes it.
                Result = pending ? new TaskCompletionSource<int>().Task : Task.FromResult(1000);
            }

            public Task<int> Result { get; }

            public int Reads { get; private set; }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Reads++;
                return Result;
            }
        }

        /// <summary>Delivers bytes in the same read as the 101 response, as one TCP segment may.</summary>
        private sealed class TailStream : DelegatingClientStream
        {
            private byte[] _tail;

            public TailStream(Stream inner, byte[] tail)
                : base(inner) => _tail = tail;

            /// <summary>Runs on the receive loop's thread before each read; its result is <see cref="SeenOnRead"/>.</summary>
            public Func<object> OnRead { get; set; }

            public object SeenOnRead { get; private set; }

            public override async Task<int> ReadAsync(
                byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                var onRead = OnRead;
                if (onRead != null)
                    SeenOnRead = onRead();

                int read = await base.ReadAsync(buffer, offset, count, cancellationToken);
                var tail = Interlocked.Exchange(ref _tail, null);
                if (tail == null)
                    return read;

                Buffer.BlockCopy(tail, 0, buffer, offset + read, tail.Length);
                return read + tail.Length;
            }
        }
    }
}
