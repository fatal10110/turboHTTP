using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Tcp;
using LoopbackPair = TurboHTTP.Tests.Transport.SocketChannelLifecycleTests.LoopbackPair;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #2013: the zero-byte wait of a direct SAEA receive may end although the socket has nothing to read.
    /// The receive then stays pending without blocking a thread, still reports what comes later, and ends at
    /// once on a dispose or a cancellation.
    /// </summary>
    [TestFixture]
    public class SaeaReceiveWithoutDataTests
    {
        // Guard only: every awaited step ends long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);
        private const int PooledBufferSize = 16 * 1024;

        public enum Later
        {
            Bytes,
            EndOfStream,
            Reset
        }

        [Test]
        public void EmptyWait_ReceiveStaysPendingAndGetsTheLaterBytes([Values] bool waitIsPending)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var wait = new EmptyWait(pair);
                using var channel = new SaeaSocketChannel(pair.Client, wait.Options);
                var target = new byte[2 * PooledBufferSize];

                var receive = await wait.StartAsync(channel, target, CancellationToken.None, waitIsPending);
                Assert.IsFalse(receive.IsCompleted, "a wait without data ended the receive");
                pair.Server.Send(new byte[] { 1, 2, 3 });

                Assert.AreEqual(3, await receive);
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 0 }, target.AsSpan(0, 4).ToArray());
                // The later bytes came from a second operation, not from a direct receive that waited for them.
                Assert.AreEqual(2, wait.Results, "the receive did not continue as a second operation");

                // The next receive is direct again: one call takes more than the pooled buffer holds.
                pair.Server.Send(new byte[target.Length]);
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => pair.Client.Available >= target.Length, "the payload never arrived");
                Assert.AreEqual(target.Length, await channel.ReceiveAsync(target, 0, target.Length, CancellationToken.None));
            }, Guard);
        }

        [Test]
        public void EmptyWait_ThenTheStreamEndsOrFails_IsReported(
            [Values(Later.EndOfStream, Later.Reset)] Later later, [Values] bool waitIsPending)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var wait = new EmptyWait(pair);
                using var channel = new SaeaSocketChannel(pair.Client, wait.Options);

                var receive = await wait.StartAsync(channel, new byte[16], CancellationToken.None, waitIsPending);
                End(pair.Server, later);
                await AssertEndedAsync(receive, later);
            }, Guard);
        }

        // The check for readable data is true here as well: neither may be taken for a wait without data.
        [TestCase(Later.EndOfStream)]
        [TestCase(Later.Reset)]
        public void PendingWait_EndedByTheStreamsEndOrFailure_IsReportedByOneOperation(Later later)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                int results = 0;
                var hooks = new SocketChannelHooks { BeforeReceiveCopy = () => Interlocked.Increment(ref results) };
                using var channel = new SaeaSocketChannel(pair.Client, ShutdownFirst(hooks));

                var receive = channel.ReceiveAsync(new byte[16], 0, 16, CancellationToken.None).AsTask();
                Assert.IsFalse(receive.IsCompleted, "nothing was sent: the receive is pending");
                End(pair.Server, later);
                await AssertEndedAsync(receive, later);
                Assert.LessOrEqual(Volatile.Read(ref results), 1, "the ended stream was taken for an empty wait");
            }, Guard);
        }

        [Test]
        public void EmptyWait_DisposedOrCancelledAfterwards_EndsAtOnceAndReleasesTheSocket(
            [Values] bool cancel, [Values] bool waitIsPending)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                var wait = new EmptyWait(pair);
                using var channel = new SaeaSocketChannel(pair.Client, wait.Options);
                using var cts = new CancellationTokenSource();

                var receive = await wait.StartAsync(channel, new byte[16], cts.Token, waitIsPending);
                Stop(channel, cts, cancel);
                await AssertCancelledAndReleasedAsync(channel, receive, cts, cancel, shutdownMayEndIt: !cancel);
            }, Guard);
        }

        // The state of the hang: the completion is marked, so the dispose leaves the outcome to it and does not
        // shut the receive side down.
        [Test]
        public void EmptyWait_DisposedOrCancelledBeforeTheSocketIsRead_EndsAtOnceAndReleasesTheSocket(
            [Values] bool cancel, [Values] bool waitIsPending)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync();
                using var cts = new CancellationTokenSource();
                SaeaSocketChannel channel = null;
                var wait = new EmptyWait(pair) { Drained = () => Stop(channel, cts, cancel) };
                channel = new SaeaSocketChannel(pair.Client, wait.Options);

                var receive = await wait.StartAsync(channel, new byte[16], cts.Token, waitIsPending);
                await AssertCancelledAndReleasedAsync(channel, receive, cts, cancel);
                Assert.AreEqual(1, wait.Results, "an operation was submitted on the disposed channel");
            }, Guard);
        }

        // The selector platforms' order on every host. The hold is longer than any test here: only the end of
        // the operation lets a channel close its socket.
        private static SocketChannelOptions ShutdownFirst(ISocketChannelObserver observer) =>
            new SocketChannelOptions(shutdownBeforeClose: true, holdTimeout: Guard + Guard, observer: observer);

        private static void Stop(SaeaSocketChannel channel, CancellationTokenSource cts, bool cancel)
        {
            if (cancel)
                cts.Cancel();
            else
                channel.Dispose();
        }

        private static void End(Socket peer, Later later)
        {
            if (later == Later.EndOfStream)
            {
                peer.Shutdown(SocketShutdown.Send);
                return;
            }

            // A zero linger time makes the close send a reset.
            peer.LingerState = new LingerOption(true, 0);
            peer.Close();
        }

        private static async Task AssertEndedAsync(Task<int> receive, Later later)
        {
            if (later == Later.EndOfStream)
            {
                Assert.AreEqual(0, await receive);
                return;
            }

            try
            {
                await receive;
                Assert.Fail("the reset was not reported");
            }
            catch (SocketException ex)
            {
                Assert.AreEqual(SocketError.ConnectionReset, ex.SocketErrorCode);
            }
        }

        // shutdownMayEndIt: a dispose shuts the socket down before it fails the caller, so the operation still at
        // the OS may end first, with the end of the stream (WSAESHUTDOWN on Windows).
        private static async Task AssertCancelledAndReleasedAsync(
            SaeaSocketChannel channel, Task<int> receive, CancellationTokenSource cts, bool cancel, bool shutdownMayEndIt = false)
        {
            try
            {
                int read = await receive;
                if (!shutdownMayEndIt || read != 0)
                    Assert.Fail($"the abandoned receive completed with {read} bytes");
            }
            catch (SocketException ex) when (shutdownMayEndIt && SocketErrorNormalizer.Normalize(ex) == SocketError.Shutdown)
            {
            }
            catch (OperationCanceledException ex)
            {
                if (cancel)
                    Assert.AreEqual(cts.Token, ex.CancellationToken);
            }

            await AbandonedSocketIoTests.WaitUntilAsync(
                () => channel.IsReleased && channel.BuffersReleased, "the ended receive never released the channel");
        }

        /// <summary>
        /// Makes a receive's zero-byte wait end without data: one byte ends it, and is taken out of the socket
        /// right before the channel looks for it.
        /// </summary>
        private sealed class EmptyWait
        {
            private readonly LoopbackPair _pair;
            private readonly SocketChannelHooks _hooks = new SocketChannelHooks();
            private int _results;

            internal EmptyWait(LoopbackPair pair)
            {
                _pair = pair;
                _hooks.BeforeReceiveCopy = OnResult;
                Options = ShutdownFirst(_hooks);
            }

            internal SocketChannelOptions Options { get; }

            /// <summary>Runs on the completing thread, once the socket is empty again.</summary>
            internal Action Drained { get; set; }

            /// <summary>The OS operations that ended with a result.</summary>
            internal int Results => Volatile.Read(ref _results);

            /// <summary>
            /// Starts a receive and returns it once its wait ended empty and the channel dealt with that: the
            /// receive is armed again, or over. A pending wait ends on another thread, one started with the
            /// byte already there may end inside the call.
            /// </summary>
            internal async Task<Task<int>> StartAsync(
                SaeaSocketChannel channel, byte[] target, CancellationToken ct, bool waitIsPending)
            {
                if (!waitIsPending)
                {
                    _pair.Server.Send(new byte[] { 0xEE });
                    await AbandonedSocketIoTests.WaitUntilAsync(() => _pair.Client.Available > 0, "the byte never arrived");
                }

                // On its own task, so a call that blocks its thread fails the test at the guard.
                var receive = await Task.Run(() => new[] { channel.ReceiveAsync(target, 0, target.Length, ct).AsTask() });
                if (waitIsPending)
                {
                    Assert.IsFalse(receive[0].IsCompleted, "nothing was sent: the receive is pending");
                    _pair.Server.Send(new byte[] { 0xEE });
                }

                // The completion is marked while the hook counts it, so an armed receive after that is the next operation.
                await AbandonedSocketIoTests.WaitUntilAsync(
                    () => Results > 0 && (channel.IsReceiveArmed || receive[0].IsCompleted),
                    "the empty wait blocked its thread");
                return receive[0];
            }

            private void OnResult()
            {
                if (Interlocked.Increment(ref _results) != 1)
                    return;

                Assert.AreEqual(1, _pair.Client.Receive(new byte[1]));
                Drained?.Invoke();
            }
        }
    }
}
