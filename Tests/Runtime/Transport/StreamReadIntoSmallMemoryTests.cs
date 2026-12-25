using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// A read into memory that is not array-backed goes through a pooled array the pool may round
    /// up; the stream still asks the channel for no more than the destination holds, so nothing is
    /// lost when more bytes are buffered than fit (#842).
    /// </summary>
    [TestFixture]
    public class StreamReadIntoSmallMemoryTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [TestCase(true)]
        [TestCase(false)]
        public void ReadAsync_NonArrayMemorySmallerThanTheBufferedPayload_ReturnsAtMostItsLengthAndLosesNothing(bool pollSelect)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var payload = new byte[300];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)(i * 7 + 1);

                pair.Server.Send(payload);
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => pair.Client.Available >= payload.Length, "the payload never arrived");

                // 100 bytes: the pool rents at least 128, so a receive sized by the rented array
                // would take more than the destination holds.
                using Stream stream = pollSelect
                    ? new SocketChannelStream(new PollSelectSocketChannel(pair.Client))
                    : new SocketChannelStream(new SaeaSocketChannel(pair.Client));
                using var destination = new NonArrayMemory(100);

                var received = new List<byte>(payload.Length);
                while (received.Count < payload.Length)
                {
                    int read = await stream.ReadAsync(destination.Memory, CancellationToken.None);
                    Assert.Greater(read, 0, "end of stream before the whole payload");
                    Assert.LessOrEqual(read, 100, "the read returned more than the destination holds");
                    received.AddRange(destination.GetSpan().Slice(0, read).ToArray());
                }

                CollectionAssert.AreEqual(payload, received, "bytes were lost or duplicated");
            }, Guard);
        }

        /// <summary>Memory with no array behind it (as native memory would be).</summary>
        internal sealed class NonArrayMemory : MemoryManager<byte>
        {
            private byte[] _buffer;

            public NonArrayMemory(int length) => _buffer = new byte[length];

            public override Span<byte> GetSpan() =>
                _buffer ?? throw new ObjectDisposedException(nameof(NonArrayMemory));

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing) => _buffer = null;
        }
    }
}
