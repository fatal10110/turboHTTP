using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;
using NonArrayMemory = TurboHTTP.Tests.Transport.StreamReadIntoSmallMemoryTests.NonArrayMemory;
using PollThreadWatch = TurboHTTP.Tests.Transport.PollSelectServiceRaceTests.PollThreadWatch;
using Send = TurboHTTP.Tests.Transport.PollSelectSocketChannelSendTests;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// PollSelect receives go straight into the caller's array: inline on the caller's thread when the
    /// kernel already has data, else from the poll thread, which alone completes the receive while it
    /// can write that array (#838).
    /// </summary>
    [TestFixture]
    public class PollSelectDirectReceiveTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        // More than the former 16 KB receive buffer.
        private const int LargeRead = 40 * 1024;

        [Test]
        public void ReceiveAsync_DataReady_CompletesInlineWithoutThePollThread()
        {
            AssertAsync.Run(async () =>
            {
                const int reads = 64;
                const int size = 256;
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                using var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                int pollThreadReceives = 0;
                hooks.ReceiveServiced = () => Interlocked.Increment(ref pollThreadReceives);

                var expected = Send.Pattern(reads * size, 7);
                pair.Server.Send(expected);
                await WaitAvailableAsync(pair.Client, expected.Length);

                // Once the thread counted its first iteration it is idle until an operation is queued.
                await AbandonedSocketIoTests.WaitUntilAsync(() => channel.PollIterations > 0, "the poll thread never started");
                long before = channel.PollIterations;

                var actual = new byte[expected.Length];
                int inline = 0;
                for (int i = 0; i < reads; i++)
                {
                    var receive = channel.ReceiveAsync(actual, i * size, size, CancellationToken.None);
                    if (receive.IsCompletedSuccessfully) inline++;
                    Assert.AreEqual(size, await receive);
                }

                long iterations = channel.PollIterations - before;
                TestContext.WriteLine($"{reads} ready receives: {inline} inline, " +
                                      $"{Volatile.Read(ref pollThreadReceives)} by the poll thread, {iterations} poll iterations");
                Assert.AreEqual(reads, inline, "a receive with data ready completes on the caller's thread");
                Assert.AreEqual(0, Volatile.Read(ref pollThreadReceives), "receives serviced by the poll thread");
                Assert.AreEqual(0, iterations, "poll-loop iterations");
                Send.AssertBytes(expected, actual);
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_MoreThan16KReady_IsReadInOneReceive()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync(bufferSize: 256 * 1024);
                using var channel = new PollSelectSocketChannel(pair.Client);
                var expected = Send.Pattern(LargeRead, 11);
                pair.Server.Send(expected);
                await WaitAvailableAsync(pair.Client, LargeRead);

                // A target at an offset: the bytes land there and nowhere else.
                var target = new byte[LargeRead + 32];
                Assert.AreEqual(LargeRead, await channel.ReceiveAsync(target, 16, LargeRead, CancellationToken.None));

                Send.AssertBytes(expected, target.AsSpan(16, LargeRead).ToArray());
                CollectionAssert.AreEqual(new byte[16], target.AsSpan(0, 16).ToArray());
                CollectionAssert.AreEqual(new byte[16], target.AsSpan(16 + LargeRead).ToArray());
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_WouldBlock_IsQueuedAndThePollThreadReadsMoreThan16KAtOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync(bufferSize: 256 * 1024);
                var hooks = new SocketChannelHooks();
                using var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var watch = new PollThreadWatch();
                var target = new byte[LargeRead];

                var receive = channel.ReceiveAsync(target, 0, LargeRead, CancellationToken.None).AsTask();
                Assert.IsFalse(receive.IsCompleted, "nothing was sent: the receive is queued, not end of stream");
                Assert.Throws<InvalidOperationException>(
                    () => channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None), "one receive at a time");

                // Hold the poll thread before its read until the whole payload is buffered.
                hooks.ReceiveServicing = watch.Hold;
                var expected = Send.Pattern(LargeRead, 13);
                pair.Server.Send(expected);
                await watch.WaitHeldAsync();
                await WaitAvailableAsync(pair.Client, LargeRead);
                watch.Release();

                Assert.AreEqual(LargeRead, await receive);
                Send.AssertBytes(expected, target);
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_ReadinessWasSpurious_StaysPendingUntilDataArrives()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                using var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                var target = new byte[16];
                var receive = channel.ReceiveAsync(target, 0, target.Length, CancellationToken.None).AsTask();

                // The poll thread saw the socket readable; take the byte away before it reads.
                var drained = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                hooks.ReceiveServicing = () =>
                {
                    if (drained.Task.IsCompleted) return;
                    pair.Client.Receive(new byte[1]);
                    drained.SetResult(channel.PollIterations);
                };
                pair.Server.Send(new byte[] { 9 });

                // The next iteration starts only after the empty read, so the bytes below cannot fill it.
                long emptyRead = await drained.Task;
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => channel.PollIterations > emptyRead, "the poll thread never went back to its loop");
                Assert.IsFalse(receive.IsCompleted, "a read that would block leaves the receive pending");
                pair.Server.Send(new byte[] { 1, 2, 3 });

                Assert.AreEqual(3, await receive, "a read that would block is not end of stream");
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, target.AsSpan(0, 3).ToArray());
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_OnThePollThreadWithASendQueued_LetsTheSendProgress()
        {
            AssertAsync.Run(async () =>
            {
                const int reads = 256;
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                using var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var data = new NonArrayMemory(8); // not array-backed: always queued for the poll thread
                int done = 0, doneAtService = -1;
                hooks.SendServicing = () =>
                    Interlocked.CompareExchange(ref doneAtService, Volatile.Read(ref done), -1);

                Task send = null;
                async Task ReadAllAsync()
                {
                    var one = new byte[1];
                    while (Volatile.Read(ref done) < reads)
                    {
                        Assert.AreEqual(1, await channel.ReceiveAsync(one, 0, 1, CancellationToken.None).ConfigureAwait(false));
                        if (send == null)
                        {
                            StringAssert.StartsWith("TurboHTTP.PollSelect-", Thread.CurrentThread.Name,
                                "the first read continues on the poll thread");
                            send = channel.SendAsync(data.Memory, CancellationToken.None).AsTask();

                            // Every further read finds data, so none would block and yield by itself.
                            Assert.IsTrue(SpinWait.SpinUntil(() => pair.Client.Available >= reads - 1, Guard),
                                "the payload never arrived");
                        }

                        Interlocked.Increment(ref done);
                    }
                }

                var loop = ReadAllAsync(); // nothing was sent yet: the first receive is queued
                pair.Server.Send(new byte[reads]);
                await loop;
                await send;

                TestContext.WriteLine($"{Volatile.Read(ref doneAtService)} of {reads} reads before the queued send was serviced");
                Assert.Less(Volatile.Read(ref doneAtService), 10, "reads done before the poll thread serviced the queued send");
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_EndOfStreamReady_ReturnsZeroInline()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var channel = new PollSelectSocketChannel(pair.Client);
                pair.Server.Shutdown(SocketShutdown.Send);
                await WaitReadableAsync(pair.Client);

                var receive = channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None);
                Assert.IsTrue(receive.IsCompletedSuccessfully);
                Assert.AreEqual(0, await receive);
            }, Guard);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReceiveAsync_InlineReceiveFails_FailsTheReturnedTaskAndFreesTheDirection(bool cancellable)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                using var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                var token = cancellable ? cts.Token : CancellationToken.None;

                hooks.ReceiveServicing = () => throw new SocketException((int)SocketError.ConnectionReset);
                Task<int> receive = null;
                Assert.DoesNotThrow(() => receive = channel.ReceiveAsync(new byte[16], 0, 16, token).AsTask(),
                    "a socket failure surfaces through the task, as from the poll thread");
                Assert.IsTrue(receive.IsFaulted);
                Assert.AreEqual(SocketError.ConnectionReset,
                    ((SocketException)receive.Exception.InnerException).SocketErrorCode);

                hooks.ReceiveServicing = null;
                pair.Server.Send(new byte[] { 5 });
                Assert.AreEqual(1, await channel.ReceiveAsync(new byte[16], 0, 16, token), "the direction is free again");
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_CancelledDuringTheInlineRead_CompletesCanceledAndDisposesTheChannel()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                using var channel = new PollSelectSocketChannel(pair.Client, new SocketChannelOptions(observer: hooks));
                using var cts = new CancellationTokenSource();
                pair.Server.Send(new byte[] { 1, 2, 3 });
                await WaitReadableAsync(pair.Client);

                hooks.ReceiveServicing = cts.Cancel;
                var receive = channel.ReceiveAsync(new byte[16], 0, 16, cts.Token).AsTask();

                // The bytes are gone from the socket, so the channel must not be usable afterwards.
                var oce = await CanceledAsync(receive);
                Assert.AreEqual(cts.Token, oce.CancellationToken, "cancellation wins over the result (#1616)");
                Assert.Throws<ObjectDisposedException>(
                    () => channel.ReceiveAsync(new byte[1], 0, 1, CancellationToken.None));
            }, Guard);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReceiveAsync_DisposedOrCancelledWhileThePollThreadCanWrite_CompletesOnlyAfterThatThread(bool cancel)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var hooks = new SocketChannelHooks();
                var channel = new PollSelectSocketChannel(
                    pair.Client, new SocketChannelOptions(disposeJoinTimeoutMs: 50, observer: hooks));
                using var cts = new CancellationTokenSource();
                using var watch = new PollThreadWatch();

                var receive = channel.ReceiveAsync(
                    new byte[16], 0, 16, cancel ? cts.Token : CancellationToken.None).AsTask();
                hooks.ReceiveServicing = watch.Hold;
                pair.Server.Send(new byte[] { 1, 2, 3 });

                try
                {
                    await watch.WaitHeldAsync();

                    // The dispose begins between this send's checks and its publish, whose abort then
                    // runs on this thread while the poll thread is about to write the target.
                    hooks.BeforePublish = cancel ? cts.Cancel : (Action)channel.Dispose;
                    using var data = new NonArrayMemory(8);
                    await CanceledAsync(channel.SendAsync(data.Memory, CancellationToken.None).AsTask());

                    Assert.IsFalse(receive.IsCompleted, "the caller got its array back while the poll thread can write it");
                }
                finally
                {
                    watch.Release();
                }

                var oce = await CanceledAsync(receive);
                if (cancel)
                    Assert.AreEqual(cts.Token, oce.CancellationToken);
                await watch.JoinAsync();
                Assert.IsNull(watch.Escaped, "the poll thread died: " + watch.Escaped);
                channel.Dispose();
            }, Guard);
        }

        [Test]
        public void ReceiveAsync_ZeroBytes_WaitsForReadability()
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var channel = new PollSelectSocketChannel(pair.Client);
                var receive = channel.ReceiveAsync(Array.Empty<byte>(), 0, 0, CancellationToken.None).AsTask();
                Assert.IsFalse(receive.IsCompleted, "a zero-byte receive completes once the socket is readable");

                pair.Server.Send(new byte[] { 7 });
                Assert.AreEqual(0, await receive);
                Assert.AreEqual(1, await channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None), "no byte was consumed");
            }, Guard);
        }

        private static Task WaitAvailableAsync(Socket socket, int count) =>
            AbandonedSocketIoTests.WaitUntilAsync(() => socket.Available >= count, "the payload never arrived");

        private static Task WaitReadableAsync(Socket socket) =>
            AbandonedSocketIoTests.WaitUntilAsync(() => socket.Poll(0, SelectMode.SelectRead), "the socket never became readable");

        private static async Task<OperationCanceledException> CanceledAsync(Task operation)
        {
            try
            {
                await operation;
            }
            catch (OperationCanceledException ex)
            {
                return ex;
            }

            Assert.Fail("the operation was not cancelled");
            return null;
        }
    }
}
