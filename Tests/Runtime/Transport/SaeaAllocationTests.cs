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
    /// for .NET only, where <c>GC.GetTotalAllocatedBytes</c> is exact across threads (a pending operation
    /// completes on another one).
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

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void PendingRead_AllocatesNothing(bool selectorPlatform, bool cancellable)
        {
            bool savedOrder = SaeaSocketChannel.ShutdownBeforeClose;
            SaeaSocketChannel.ShutdownBeforeClose = selectorPlatform;
            try
            {
                AssertAsync.Run(async () =>
                {
                    using var pair = await LoopbackPair.CreateAsync().ConfigureAwait(false);
                    using var stream = new SaeaStream(new SaeaSocketChannel(pair.Client));
                    using var cts = new CancellationTokenSource();
                    var token = cancellable ? cts.Token : CancellationToken.None;
                    var message = new byte[128];
                    var target = new byte[1024];
                    await MeasureAsync("read", count => ReadAsync(pair.Server, message, stream, target, token, count)).ConfigureAwait(false);
                }, Guard);
            }
            finally
            {
                SaeaSocketChannel.ShutdownBeforeClose = savedOrder;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PendingWrite_AllocatesNothing(bool cancellable)
        {
            AssertAsync.Run(async () =>
            {
                using var pair = await LoopbackPair.CreateAsync(bufferSize: 64 * 1024).ConfigureAwait(false);
                using var stream = new SaeaStream(new SaeaSocketChannel(pair.Client));
                using var cts = new CancellationTokenSource();
                var token = cancellable ? cts.Token : CancellationToken.None;
                // More than both socket buffers hold, in several chunks, so a chunk of every write goes pending.
                var message = new byte[512 * 1024];
                var sink = new byte[64 * 1024];
                await MeasureAsync("write", count => WriteAsync(pair.Server, sink, stream, message, token, count)).ConfigureAwait(false);
            }, Guard);
        }

        private static async Task MeasureAsync(string operation, Func<int, Task> run)
        {
            await run(Warmup).ConfigureAwait(false);

            var rounds = new AllocationRounds();
            for (int round = 0; round < Rounds; round++)
            {
                long start = GC.GetTotalAllocatedBytes(precise: true);
                await run(OperationsPerRound).ConfigureAwait(false);
                rounds.AddRound(GC.GetTotalAllocatedBytes(precise: true) - start, OperationsPerRound);
            }

            TestContext.WriteLine($"[#845] bytes per pending {operation}: {rounds.BytesPerUnit}, {rounds.Describe()}");
            // Less than one object per operation: the runtime's own threads add a few bytes to some rounds.
            Assert.Less(rounds.BytesPerUnit, SmallestObjectBytes, $"bytes per pending {operation}: {rounds.Describe()}");
        }

        private static async Task ReadAsync(
            Socket peer, byte[] message, SaeaStream stream, byte[] target, CancellationToken token, int count)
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
            Socket peer, byte[] sink, SaeaStream stream, byte[] message, CancellationToken token, int count)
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
