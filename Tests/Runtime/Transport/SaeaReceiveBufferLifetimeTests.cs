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
    /// The SAEA channel's in-flight flag covers every use of its pooled receive buffer: a dispose
    /// between a receive's result and the caller's copy out of the buffer leaves the buffer with the
    /// channel until the copy ended (#847), and a cancellation never waits for an operation the OS
    /// has not ended yet (#848).
    /// </summary>
    [TestFixture]
    public class SaeaReceiveBufferLifetimeTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        private bool _savedOrder;

        [SetUp]
        public void SetUp() => _savedOrder = SaeaSocketChannel.ShutdownBeforeClose;

        [TearDown]
        public void TearDown() => SaeaSocketChannel.ShutdownBeforeClose = _savedOrder;

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void Dispose_BetweenTheResultAndTheCopy_KeepsTheBufferUntilTheCopyEnded(bool dataFirst, bool shutdownFirst)
        {
            AssertAsync.Run(async () =>
            {
                SaeaSocketChannel.ShutdownBeforeClose = shutdownFirst;
                using var pair = await LoopbackPair.CreateAsync();
                var channel = new SaeaSocketChannel(pair.Client);
                var payload = new byte[32];
                for (int i = 0; i < payload.Length; i++)
                    payload[i] = (byte)(i + 1);

                // Data already buffered usually completes the receive synchronously; data sent after
                // it was submitted completes it on the OS completion. Both hand the result over.
                if (dataFirst)
                {
                    pair.Server.Send(payload);
                    await AbandonedSocketIoTests.WaitUntilAsync(
                        () => pair.Client.Available >= payload.Length, "the payload never arrived");
                }

                int releasedAtCopy = -1;
                channel.TestHookBeforeReceiveCopy = () =>
                {
                    channel.Dispose();
                    Volatile.Write(ref releasedAtCopy, channel.BuffersReleased ? 1 : 0);
                };

                var target = new byte[64];
                var receive = channel.ReceiveAsync(target, 0, target.Length, CancellationToken.None).AsTask();
                if (!dataFirst)
                    pair.Server.Send(payload);

                int read = await receive;

                Assert.AreEqual(0, Volatile.Read(ref releasedAtCopy),
                    "Dispose returned the receive buffer to the pool before the copy out of it");
                Assert.Greater(read, 0);
                Assert.IsTrue(target.AsSpan(0, read).SequenceEqual(payload.AsSpan(0, read)), "the copied bytes are the payload");
                Assert.IsTrue(channel.BuffersReleased, "the receive's end released the buffers once the copy ended");
            }, Guard);
        }

        [Test]
        public void Cancel_ReceiveNotEndedAtTheOs_ReturnsWithoutWaitingAndReleasesOnlyWhenItEnds()
        {
            AssertAsync.Run(async () =>
            {
                SaeaSocketChannel.ShutdownBeforeClose = true;
                using var pair = await LoopbackPair.CreateAsync();
                var channel = new SaeaSocketChannel(pair.Client);
                // Longer than the test: only the end of the receive may release the buffers.
                channel.SetDrainTimeoutForTest((int)(Guard + Guard).TotalMilliseconds);

                // The OS completion is held on its own thread until the test lets it go: an operation
                // that has not ended yet when the cancellation callback runs.
                using var receiveMayEnd = new ManualResetEventSlim(false);
                int ended = 0;
                channel.TestHookReceiveEnded = _ =>
                {
                    Volatile.Write(ref ended, 1);
                    receiveMayEnd.Wait(Guard);
                };

                using var cts = new CancellationTokenSource();
                var receive = channel.ReceiveAsync(new byte[16], 0, 16, cts.Token).AsTask();
                Assert.IsFalse(receive.IsCompleted, "nothing was sent: the receive is pending");

                try
                {
                    // The callback disposes the channel inline. Had it waited for the receive to end,
                    // it could only return after the held completion ran, which releases the channel.
                    cts.Cancel();
                    Assert.IsFalse(channel.IsReleased, "the cancellation callback waited for the OS operation");

                    try
                    {
                        await receive;
                        Assert.Fail("the cancelled receive completed");
                    }
                    catch (OperationCanceledException e)
                    {
                        Assert.AreEqual(cts.Token, e.CancellationToken);
                    }

                    pair.Server.Shutdown(SocketShutdown.Both);
                    await AbandonedSocketIoTests.WaitUntilAsync(() => Volatile.Read(ref ended) != 0, "the receive never reached its completion");
                    Assert.IsFalse(channel.BuffersReleased, "the buffers were returned while the OS operation was in flight");
                }
                finally
                {
                    receiveMayEnd.Set();
                }

                await AbandonedSocketIoTests.WaitUntilAsync(() => channel.BuffersReleased, "the ended receive never returned the buffers");
                Assert.IsTrue(channel.IsReleased);
            }, Guard + Guard + Guard);
        }
    }
}
