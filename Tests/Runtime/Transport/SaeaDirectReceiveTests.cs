using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #845: on selector platforms the SAEA channel receives straight into the caller's array and does not
    /// touch it once the receive was cancelled or disposed, even while the OS operation is still in flight.
    /// </summary>
    [TestFixture]
    public class SaeaDirectReceiveTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);
        private const int PooledBufferSize = 16 * 1024;

        // The selector platforms' order on every host. The hold is longer than any test here: only the end of
        // the operation lets a channel close its socket.
        private static SocketChannelOptions ShutdownFirst(ISocketChannelObserver observer = null) =>
            new SocketChannelOptions(shutdownBeforeClose: true, holdTimeout: Guard + Guard, observer: observer);

        [Test]
        public void ArrayBackedRead_LargerThanThePooledBuffer_IsOneReceive()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var stream = new SocketChannelStream(new SaeaSocketChannel(pair.Client, ShutdownFirst()));
                var payload = Payload(2 * PooledBufferSize);
                pair.Server.Send(payload);
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => pair.Client.Available >= payload.Length, "the payload never arrived");

                // An offset, so a receive that ignores the segment is seen too.
                const int offset = 5;
                var target = new byte[payload.Length + 2 * offset];
                int read = await stream.ReadAsync(target.AsMemory(offset, payload.Length), CancellationToken.None);

                // A receive through the channel's pooled buffer returns at most that buffer's size.
                Assert.AreEqual(payload.Length, read, "the read went through the pooled buffer");
                Assert.IsTrue(target.AsSpan(offset, read).SequenceEqual(payload));
                Assert.IsTrue(target.AsSpan(0, offset).SequenceEqual(new byte[offset]), "bytes before the segment");
                Assert.IsTrue(target.AsSpan(offset + read).SequenceEqual(new byte[offset]), "bytes after the segment");
            }, Guard);
        }

        [Test]
        public void PendingRead_ThenEndOfStream_ReturnsTheBytesThenZero()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var stream = new SocketChannelStream(new SaeaSocketChannel(pair.Client, ShutdownFirst()));
                var target = new byte[64];

                var first = stream.ReadAsync(target.AsMemory(), CancellationToken.None);
                Assert.IsFalse(first.IsCompleted, "nothing was sent: the read is pending");
                pair.Server.Send(new byte[] { 1, 2, 3 });
                Assert.AreEqual(3, await first);
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 0 }, target.AsSpan(0, 4).ToArray());

                var second = stream.ReadAsync(target.AsMemory(), CancellationToken.None);
                Assert.IsFalse(second.IsCompleted, "nothing was sent: the read is pending");
                pair.Server.Shutdown(SocketShutdown.Send);
                Assert.AreEqual(0, await second);
            }, Guard);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FailedRead_WithTheOsOperationStillInFlight_NeverWritesIntoTheCallersArray(bool cancel)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new SaeaSocketChannel(pair.Client, ShutdownFirst(hooks));

                // The peer's bytes ended the OS wait, but its completion is held back on its own thread.
                using var receiveMayEnd = new ManualResetEventSlim(false);
                int ended = 0;
                hooks.ReceiveEnded = _ =>
                {
                    Volatile.Write(ref ended, 1);
                    receiveMayEnd.Wait(Guard);
                };

                using var cts = new CancellationTokenSource();
                var target = new byte[64];
                var receive = channel.ReceiveAsync(target, 0, target.Length, cts.Token).AsTask();
                Assert.IsFalse(receive.IsCompleted, "nothing was sent: the receive is pending");
                var reused = new byte[target.Length];
                try
                {
                    pair.Server.Send(Payload(32));
                    await AbandonedSocketIoTests.WaitUntilAsync(
                        () => Volatile.Read(ref ended) != 0, "the receive never reached its completion");

                    if (cancel)
                        cts.Cancel();
                    else
                        channel.Dispose();

                    try
                    {
                        await receive;
                        Assert.Fail("the abandoned receive completed");
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    // The caller has its array back, e.g. returned to the pool and rented by someone else.
                    Array.Fill(reused, (byte)0xAA);
                    Array.Fill(target, (byte)0xAA);
                    Assert.IsFalse(channel.BuffersReleased, "released with the OS operation in flight");
                }
                finally
                {
                    receiveMayEnd.Set();
                }

                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => channel.BuffersReleased, "the ended receive never released the channel");
                CollectionAssert.AreEqual(reused, target, "the late completion wrote into the caller's array");
            }, Guard + Guard + Guard);
        }

        [Test]
        public void ReceiveStartedBeforeThePreviousResultWasTaken_IsRefusedAndKeepsThatResult()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var channel = new SaeaSocketChannel(pair.Client);
                pair.Server.Send(new byte[] { 7 });
                await AbandonedSocketIoTests.WaitUntilAsync(() => pair.Client.Available > 0, "the byte never arrived");

                var first = channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None);
                await AbandonedSocketIoTests.WaitUntilAsync(() => first.IsCompleted, "the first receive never ended");
                try
                {
                    await channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None);
                    Assert.Fail("a second receive reused the source of the first");
                }
                catch (InvalidOperationException)
                {
                }

                Assert.AreEqual(1, await first);

                var third = channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None);
                pair.Server.Send(new byte[] { 8 });
                Assert.AreEqual(1, await third, "the refused call left the channel usable");
            }, Guard);
        }

        private static byte[] Payload(int length)
        {
            var payload = new byte[length];
            for (int i = 0; i < length; i++)
                payload[i] = (byte)(i % 251 + 1);
            return payload;
        }
    }
}
