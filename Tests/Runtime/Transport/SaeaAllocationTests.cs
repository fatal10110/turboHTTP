#if NETCOREAPP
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
    /// #845: a pending SAEA read or write allocates nothing once warm, with a cancellable token too. Compiled
    /// for .NET only, where <see cref="FlowAllocations"/> is exact across threads (a pending operation completes
    /// on another one) and blind to the test host's own threads (#1854).
    /// </summary>
    [TestFixture]
    public class SaeaAllocationTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
        private const long SmallestObjectBytes = 24;
        private const int Warmup = 100;
        private const int Rounds = 5;
        // Enough that a round's fixed cost (the state machine of the test's own loop) is a byte or two per operation.
        private const int OperationsPerRound = 200;

        // Far more than the budget allows a round, so a counter that sees other threads fails every round.
        private const long ForeignBytesPerRound = 1024 * 1024;
        private static object s_allocated;

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void PendingRead_AllocatesNothing(bool selectorPlatform, bool cancellable)
        {
            AssertAllocatesNothing("read", MeasureReads(selectorPlatform, cancellable));
        }

        // #2013: every read's zero-byte wait ends without data, so the read continues as a second operation.
        [Test]
        public void PendingRead_WhoseWaitEndedWithoutData_AllocatesNothing()
        {
            var rounds = MeasureContinuedReads(out int results);

            AssertAllocatesNothing("continued read", rounds);
            Assert.AreEqual(2 * (Warmup + Rounds * OperationsPerRound), results, "every read takes two operations");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PendingWrite_AllocatesNothing(bool cancellable)
        {
            AssertAllocatesNothing("write", MeasureWrites(cancellable));
        }

        // #1854: the test host may allocate through every round.
        [Test]
        public void PendingRead_WhileAnotherThreadAllocates_AllocatesNothing()
        {
            using var foreign = new AllocatingThread();
            AssertAllocatesNothing("read", MeasureReads(selectorPlatform: true, cancellable: true, foreign: foreign));
        }

        [Test]
        public void PendingWrite_WhileAnotherThreadAllocates_AllocatesNothing()
        {
            using var foreign = new AllocatingThread();
            AssertAllocatesNothing("write", MeasureWrites(cancellable: true, foreign: foreign));
        }

        // The gate's own check: one object per operation, on the starting or on the completing side, is over the budget.
        [TestCase(true)]
        [TestCase(false)]
        public void PendingRead_OneObjectPerRead_IsOverTheBudget(bool completing)
        {
            var rounds = MeasureReads(selectorPlatform: true, cancellable: true, prepare: hooks =>
            {
                if (completing)
                    hooks.BeforeReceiveCopy = AllocateOneObject;
                else
                    hooks.Activated = AllocateOneObject;
            });

            Assert.GreaterOrEqual(rounds.BytesPerUnit, SmallestObjectBytes, rounds.Describe());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PendingWrite_OneObjectPerWrite_IsOverTheBudget(bool completing)
        {
            var rounds = MeasureWrites(cancellable: true, prepare: hooks =>
            {
                if (completing)
                    hooks.SendResult = AllocateOneObject;
                else
                    hooks.Activated = AllocateOneObject;
            });

            Assert.GreaterOrEqual(rounds.BytesPerUnit, SmallestObjectBytes, rounds.Describe());
        }

        private static void AllocateOneObject() => Volatile.Write(ref s_allocated, new object());

        private static void AssertAllocatesNothing(string operation, AllocationRounds rounds)
        {
            TestContext.WriteLine($"[#845] bytes per pending {operation}: {rounds.BytesPerUnit}, {rounds.Describe()}");
            // Less than one object per operation: a round has the fixed cost of the test's own loop.
            Assert.Less(rounds.BytesPerUnit, SmallestObjectBytes, $"bytes per pending {operation}: {rounds.Describe()}");
        }

        private static AllocationRounds MeasureReads(
            bool selectorPlatform, bool cancellable, AllocatingThread foreign = null, Action<SocketChannelHooks> prepare = null)
        {
            var rounds = new AllocationRounds();
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync().ConfigureAwait(false);
                var options = new SocketChannelOptions(shutdownBeforeClose: selectorPlatform, observer: HooksOf(prepare));
                using var stream = new SocketChannelStream(new SaeaSocketChannel(pair.Client, options));
                using var cts = new CancellationTokenSource();
                var token = cancellable ? cts.Token : CancellationToken.None;
                var message = new byte[128];
                var target = new byte[1024];
                await MeasureAsync(rounds, foreign, count => ReadAsync(pair.Server, message, stream, target, token, count)).ConfigureAwait(false);
            }, Guard);
            return rounds;
        }

        // results: the OS operations that ended with a result.
        private static AllocationRounds MeasureContinuedReads(out int results)
        {
            var rounds = new AllocationRounds();
            int ended = 0;
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync().ConfigureAwait(false);
                var drained = new byte[1];
                var hooks = new SocketChannelHooks
                {
                    BeforeReceiveCopy = () =>
                    {
                        // A read's first operation is the wait: take the byte that ended it out of the socket.
                        if (Interlocked.Increment(ref ended) % 2 == 1)
                            pair.Client.Receive(drained);
                    }
                };
                using var channel = new SaeaSocketChannel(
                    pair.Client, new SocketChannelOptions(shutdownBeforeClose: true, observer: hooks));
                using var stream = new SocketChannelStream(channel);
                using var cts = new CancellationTokenSource();
                var token = cts.Token;
                var wake = new byte[1];
                var message = new byte[128];
                var target = new byte[1024];
                // One delegate for the whole run: a closure per read would count.
                Func<bool> continued = () => Volatile.Read(ref ended) % 2 == 1 && channel.IsReceiveArmed;

                await MeasureAsync(rounds, null, async count =>
                {
                    for (int i = 0; i < count; i++)
                    {
                        var read = stream.ReadAsync(target.AsMemory(), token);
                        if (read.IsCompleted)
                            Assert.Fail("the read did not go pending");
                        pair.Server.Send(wake);
                        // Sent earlier, the message would make the socket readable for the wait's own check.
                        if (!SpinWait.SpinUntil(continued, Guard / 2))
                            Assert.Fail("the read did not continue after its wait ended without data");
                        pair.Server.Send(message);
                        if (await read.ConfigureAwait(false) != message.Length)
                            Assert.Fail("the continued read did not get the message");
                    }
                }).ConfigureAwait(false);
            }, Guard);
            results = Volatile.Read(ref ended);
            return rounds;
        }

        // Without a hook the channel has no observer, as in production.
        private static SocketChannelHooks HooksOf(Action<SocketChannelHooks> prepare)
        {
            if (prepare == null)
                return null;

            var hooks = new SocketChannelHooks();
            prepare(hooks);
            return hooks;
        }

        private static AllocationRounds MeasureWrites(
            bool cancellable, AllocatingThread foreign = null, Action<SocketChannelHooks> prepare = null)
        {
            var rounds = new AllocationRounds();
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync(bufferSize: 64 * 1024).ConfigureAwait(false);
                var options = new SocketChannelOptions(observer: HooksOf(prepare));
                using var stream = new SocketChannelStream(new SaeaSocketChannel(pair.Client, options));
                using var cts = new CancellationTokenSource();
                var token = cancellable ? cts.Token : CancellationToken.None;
                // More than both socket buffers hold, in several chunks, so a chunk of every write goes pending.
                var message = new byte[512 * 1024];
                var sink = new byte[64 * 1024];
                await MeasureAsync(rounds, foreign, count => WriteAsync(pair.Server, sink, stream, message, token, count)).ConfigureAwait(false);
            }, Guard);
            return rounds;
        }

        private static async Task MeasureAsync(AllocationRounds rounds, AllocatingThread foreign, Func<int, Task> run)
        {
            var flow = FlowAllocations.Start();
            await run(Warmup).ConfigureAwait(false);

            for (int round = 0; round < Rounds; round++)
            {
                long start = flow.Read();
                await run(OperationsPerRound).ConfigureAwait(false);
                foreign?.WaitForBurst(ForeignBytesPerRound);
                rounds.AddRound(flow.Read() - start, OperationsPerRound);
            }
        }

        private static async Task ReadAsync(
            Socket peer, byte[] message, SocketChannelStream stream, byte[] target, CancellationToken token, int count)
        {
            for (int i = 0; i < count; i++)
            {
                // Nothing is sent before the read started, so every read is pending.
                var read = stream.ReadAsync(target.AsMemory(), token);
                if (read.IsCompleted)
                    Assert.Fail("the read did not go pending");
                peer.Send(message);
                int received = await read.ConfigureAwait(false);
                while (received < message.Length)
                    received += await stream.ReadAsync(target.AsMemory(), token).ConfigureAwait(false);
            }
        }

        private static async Task WriteAsync(
            Socket peer, byte[] sink, SocketChannelStream stream, byte[] message, CancellationToken token, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var write = stream.WriteAsync(message, token);
                if (write.IsCompleted)
                    Assert.Fail("the write did not go pending");
                for (int received = 0; received < message.Length;)
                    received += peer.Receive(sink, 0, sink.Length, SocketFlags.None);
                await write.ConfigureAwait(false);
            }
        }
    }
}
#endif
