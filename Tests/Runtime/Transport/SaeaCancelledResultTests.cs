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
    /// #1526: the token's registration disposes the channel, and the OS result of the pending
    /// operation can arrive before that dispose fails it (the shutdown ends a pending receive with
    /// end of stream, or the peer's bytes were already there). Cancellation wins over that result:
    /// the operation throws OperationCanceledException with the caller's token. Each test cancels the
    /// token from a hook that runs after the result arrived and before the caller gets it.
    /// </summary>
    [TestFixture]
    public class SaeaCancelledResultTests
    {
        // Guard only: every step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [TestCase(false)]
        [TestCase(true)]
        public void Saea_ReceiveCompletesAfterCancelDisposedTheChannel_ThrowsOperationCanceled(bool endOfStream)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new SaeaSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // The interleaving of #1526: the OS completion is marked first, so the dispose
                    // run by the cancellation leaves the receive to that completion's result.
                    hooks.ReceiveCompletionMarked = _ => cts.Cancel();
                    var buffer = new byte[16];
                    var receive = channel.ReceiveAsync(buffer, 0, buffer.Length, cts.Token).AsTask();
                    Assert.IsFalse(receive.IsCompleted, "nothing was sent: the receive is pending");

                    if (endOfStream)
                        pair.Server.Shutdown(SocketShutdown.Send);
                    else
                        pair.Server.Send(new byte[] { 1, 2, 3, 4 });

                    await AssertEndsAsync(receive, "the receive never ended");
                    var oce = await AssertCanceledAsync(receive);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    CollectionAssert.AreEqual(new byte[16], buffer, "a cancelled receive copies nothing out");
                    Assert.IsTrue(channel.IsReleased, "the receive's end released the disposed channel");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [Test]
        public void Saea_TokenCancelledOnceReceiveResultIsHandedOver_ThrowsOperationCanceled()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new SaeaSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // Runs on the awaiting thread with the result in hand, whether the receive
                    // completed synchronously or through its completion.
                    hooks.BeforeReceiveCopy = () => cts.Cancel();
                    pair.Server.Send(new byte[] { 1, 2, 3, 4 });

                    var buffer = new byte[16];
                    var receive = channel.ReceiveAsync(buffer, 0, buffer.Length, cts.Token).AsTask();

                    await AssertEndsAsync(receive, "the receive never ended");
                    var oce = await AssertCanceledAsync(receive);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    CollectionAssert.AreEqual(new byte[16], buffer, "a cancelled receive copies nothing out");
                    Assert.IsTrue(channel.IsReleased, "the receive's end released the disposed channel");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [Test]
        public void Saea_TokenCancelledOnceSendResultIsHandedOver_ThrowsOperationCanceled()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new SaeaSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // The last chunk's result is in hand when the cancellation disposes the channel:
                    // no later loop check would see it.
                    hooks.SendResult = () => cts.Cancel();
                    var send = channel.SendAsync(new byte[16], cts.Token).AsTask();

                    await AssertEndsAsync(send, "the send never ended");
                    var oce = await AssertCanceledAsync(send);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    Assert.IsTrue(channel.IsReleased, "the send's end released the disposed channel");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        private static async Task AssertEndsAsync(Task task, string message)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Guard));
            Assert.AreSame(task, winner, message);
        }

        private static async Task<OperationCanceledException> AssertCanceledAsync(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException e)
            {
                return e;
            }
            catch (Exception e)
            {
                Assert.Fail($"expected a cancelled operation, got {task.Status}: {e}");
            }

            Assert.Fail("Expected OperationCanceledException, but the operation completed.");
            return null;
        }
    }
}
