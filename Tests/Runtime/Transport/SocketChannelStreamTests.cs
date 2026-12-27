using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;
using NonArrayMemory = TurboHTTP.Tests.Transport.StreamReadIntoSmallMemoryTests.NonArrayMemory;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>#841: the one stream over both socket channels, and the one way a token disposes a channel.</summary>
    [TestFixture]
    public class SocketChannelStreamTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SyncReadAndWrite_ThrowNotSupported_AndLeaveTheConnectionUsable(bool pollSelect)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using Stream stream = Create(pair, pollSelect);
                // Something to read and room to write: a blocking implementation returns instead of hanging.
                pair.Server.Send(new byte[] { 7 });
                var buffer = new byte[1];

                Assert.Throws<NotSupportedException>(() => stream.Read(buffer, 0, 1));
                Assert.Throws<NotSupportedException>(() => stream.Write(buffer, 0, 1));

                Assert.AreEqual(1, await stream.ReadAsync(buffer, 0, 1, CancellationToken.None), "the refused read took the byte");
                Assert.AreEqual(7, buffer[0]);
                await stream.WriteAsync(new byte[] { 9 }, 0, 1, CancellationToken.None);
                Assert.AreEqual(1, pair.Server.Receive(buffer));
                Assert.AreEqual(9, buffer[0], "the refused write sent its byte");
            }, Guard);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReadAsync_NonArrayMemoryRefused_ReturnsThePooledArray(bool pollSelect)
        {
            const int reads = 200;
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using Stream stream = Create(pair, pollSelect);
                using var destination = new NonArrayMemory(100);
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                long before = ByteArrayPool.GetDiagnostics().ActiveCount;
                for (int i = 0; i < reads; i++)
                {
                    try
                    {
                        await stream.ReadAsync(destination.Memory, cts.Token);
                        Assert.Fail("a read with a cancelled token must be refused");
                    }
                    catch (OperationCanceledException ex)
                    {
                        Assert.AreEqual(cts.Token, ex.CancellationToken);
                    }
                }

                // The counter is process-wide, so leave room for other owners; a leak adds one per read.
                Assert.Less(ByteArrayPool.GetDiagnostics().ActiveCount - before, reads / 2, "refused reads kept their pooled array");
            }, Guard);
        }

        [Test]
        public void DisposeOnCancel_BeginsTheDispose_AndNeverRunsTheBlockingOne()
        {
            var channel = new RecordingChannel();
            using var cts = new CancellationTokenSource();

            using (SocketChannelCancellation.DisposeOnCancel(channel, cts.Token))
            {
                Assert.AreEqual(0, channel.BeginDisposeCalls);
                cts.Cancel();
            }

            Assert.AreEqual(1, channel.BeginDisposeCalls);
            Assert.AreEqual(0, channel.DisposeCalls, "a token callback must not wait for the channel's owner thread");
        }

        [Test]
        public void Dispose_DisposesTheChannelOnce_AndRefusesLaterCalls()
        {
            var channel = new RecordingChannel();
            var stream = new SocketChannelStream(channel);

            stream.Dispose();
            stream.Dispose();

            Assert.AreEqual(1, channel.DisposeCalls);
            Assert.IsFalse(stream.CanRead);
            Assert.IsFalse(stream.CanWrite);
            Assert.Throws<ObjectDisposedException>(() => _ = stream.ReadAsync(new byte[1].AsMemory()));
            Assert.Throws<ObjectDisposedException>(() => _ = stream.WriteAsync(new byte[1].AsMemory()));
        }

        private static Stream Create(LoopbackPair pair, bool pollSelect) =>
            new SocketChannelStream(pollSelect
                ? (ISocketChannel)new PollSelectSocketChannel(pair.Client)
                : new SaeaSocketChannel(pair.Client));

        private sealed class RecordingChannel : ISocketChannel
        {
            public int BeginDisposeCalls { get; private set; }
            public int DisposeCalls { get; private set; }

            public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct) => default;
            public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => default;
            public void BeginDispose() => BeginDisposeCalls++;
            public void Dispose() => DisposeCalls++;
        }
    }
}
