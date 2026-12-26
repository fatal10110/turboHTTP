using System;
using System.Buffers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #415: a pending operation can fail with a plain socket error after the caller cancelled it
    /// (PollSelect's poll thread met the socket the cancellation had shut down but not yet closed).
    /// The caller's cancellation must still win. Each test makes the channel's own socket call fail,
    /// and cancels the token from a hook that runs after that failure and before it completes the
    /// operation. #1616: cancellation wins over a PollSelect result as well, as it does for SAEA
    /// since #1526 (SaeaCancelledResultTests): the poll thread can complete the operation after the
    /// registration began the dispose.
    /// </summary>
    [TestFixture]
    public class SocketChannelCancellationWinsTests
    {
        // Guard only: every step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        [Test]
        public void SendAsync_PollThreadHitsShutDownSocketAfterCancel_CompletesCanceledWithTheCallersToken()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // The cancellation's teardown, frozen half way: the socket is shut down, not closed.
                    pair.Client.Shutdown(SocketShutdown.Send);
                    hooks.SendFailing = () => cts.Cancel();

                    // Memory that is not array-backed skips the inline attempt, so the poll thread
                    // makes the send call and meets the shut-down socket (WSAESHUTDOWN / EPIPE).
                    using var payload = new NonArrayMemory(1024);
                    var send = channel.SendAsync(payload.Memory, cts.Token).AsTask();

                    await AssertEndsAsync(send, "the send never ended");
                    var oce = await AssertCanceledAsync(send);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    Assert.IsInstanceOf<SocketException>(oce.InnerException, "the poll thread's error is kept as the cause");
                    StringAssert.StartsWith("Socket I/O was cancelled", oce.Message, "the cancellation's message, not the socket error's");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [Test]
        public void SendAsync_InlineSendHitsShutDownSocketAfterCancel_CompletesCanceledWithTheCallersToken()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // The socket is shut down, not closed (as by another operation's cancellation on
                    // the same token), and the token is cancelled while the inline send fails.
                    pair.Client.Shutdown(SocketShutdown.Send);
                    hooks.SendFailing = () => cts.Cancel();

                    // Array-backed memory: the caller's thread makes the send call (inline attempt),
                    // and its failure is thrown from SendAsync itself; the async lambda captures it.
                    Func<Task> start = async () => await channel.SendAsync(new byte[1024], cts.Token);
                    var send = start();

                    await AssertEndsAsync(send, "the send never ended");
                    var oce = await AssertCanceledAsync(send);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    Assert.IsInstanceOf<SocketException>(oce.InnerException, "the inline send's error is kept as the cause");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [Test]
        public void ReceiveAsync_PollThreadHitsResetAfterCancel_CompletesCanceledWithTheCallersToken()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    int failures = 0;
                    hooks.ReceiveFailing = () =>
                    {
                        Interlocked.Increment(ref failures);
                        cts.Cancel();
                    };
                    var receive = channel.ReceiveAsync(new byte[16], 0, 16, cts.Token).AsTask();

                    // An abortive close (RST): the poll thread's receive fails with ConnectionReset.
                    pair.Server.LingerState = new LingerOption(true, 0);
                    pair.Server.Close();

                    await AssertEndsAsync(receive, "the receive never ended");
                    if (await EndedWithoutFailureAsync(receive))
                    {
                        Assert.AreEqual(0, Volatile.Read(ref failures), "a receive that ended normally never failed");
                        return;
                    }

                    var oce = await AssertCanceledAsync(receive);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    Assert.IsInstanceOf<SocketException>(oce.InnerException, "the poll thread's error is kept as the cause");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [Test]
        public void Saea_ReceiveEndsWithResetAfterCancel_CompletesCanceledWithTheCallersToken()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new SaeaSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    hooks.ReceiveCompletionMarked = _ => cts.Cancel();
                    var receive = channel.ReceiveAsync(new byte[16], 0, 16, cts.Token).AsTask();
                    Assert.IsFalse(receive.IsCompleted, "nothing was sent: the receive is pending");

                    // An abortive close (RST): the receive completes with ConnectionReset.
                    pair.Server.LingerState = new LingerOption(true, 0);
                    pair.Server.Close();

                    await AssertEndsAsync(receive, "the receive never ended");

                    // The hook cancels whatever the completion carries, so even an end of stream
                    // loses to the cancellation (#1526).
                    var oce = await AssertCanceledAsync(receive);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    if (oce.InnerException == null)
                    {
                        // Android IL2CPP (emulator, API 33): the peer's FIN arrives ahead of its RST,
                        // so the receive ended with end of stream and there is no socket error to keep.
                        TestContext.WriteLine("the peer's FIN arrived before its reset: no socket error to keep on this runtime");
                        return;
                    }

                    Assert.IsInstanceOf<SocketException>(oce.InnerException, "the socket error is kept as the cause");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReceiveAsync_PollThreadCompletesAfterCancelBeganTheDispose_CompletesCanceledWithTheCallersToken(bool endOfStream)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // Runs on the poll thread once its receive read the peer's bytes (or end of
                    // stream) and before it completes the receive: the registration begins the
                    // dispose inline, and the receive is still completed with that result (#1616).
                    hooks.ReceiveServiced = () => cts.Cancel();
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
                    Assert.Throws<ObjectDisposedException>(
                        () => channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None),
                        "the cancellation disposed the channel the result came from");
                }
                finally
                {
                    channel.Dispose();
                }
            });
        }

        [Test]
        public void SendAsync_PollThreadCompletesAfterCancelBeganTheDispose_CompletesCanceledWithTheCallersToken()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                try
                {
                    // Runs on the poll thread once the queued send wrote its last byte and before it
                    // completes the send: the registration begins the dispose inline (#1616).
                    hooks.SendServiced = () => cts.Cancel();

                    // Not array-backed: the send is queued for the poll thread instead of sent inline.
                    using var payload = new NonArrayMemory(16);
                    var send = channel.SendAsync(payload.Memory, cts.Token).AsTask();

                    await AssertEndsAsync(send, "the send never ended");
                    var oce = await AssertCanceledAsync(send);
                    Assert.AreEqual(cts.Token, oce.CancellationToken, "cancelled with the caller's token");
                    Assert.Throws<ObjectDisposedException>(
                        () => channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None),
                        "the cancellation disposed the channel the result came from");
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

        /// <summary>
        /// True when the receive ended with end of stream instead of failing. On the Android IL2CPP
        /// player (emulator, API 33) the peer's abortive close ends the receive with end of stream (a
        /// FIN ahead of the RST), so there is no failure to race there. The wrapper under test is the
        /// same managed code on every runtime, and the Editor and the Mono players drive the reset.
        /// </summary>
        private static async Task<bool> EndedWithoutFailureAsync(Task<int> receive)
        {
            if (receive.Status != TaskStatus.RanToCompletion)
                return false;

            Assert.AreEqual(0, await receive, "only the peer's close ends this receive");
            TestContext.WriteLine("the peer's FIN arrived before its reset: no failure to race on this runtime");
            return true;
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

            Assert.Fail("the operation did not fail");
            return null;
        }

        /// <summary>Memory with no backing array (MemoryMarshal.TryGetArray is false).</summary>
        private sealed class NonArrayMemory : MemoryManager<byte>
        {
            private readonly byte[] _buffer;

            public NonArrayMemory(int length) => _buffer = new byte[length];

            public override Span<byte> GetSpan() => _buffer;

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin()
            {
            }

            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
