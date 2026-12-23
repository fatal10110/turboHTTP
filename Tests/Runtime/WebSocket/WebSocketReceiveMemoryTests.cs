#if NETCOREAPP
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Memory of the receive path, measured through a real connection on the receive loop's own thread: heap bytes per
    /// message (#1146) and bytes held at once for a fragmented message (#1096). Compiled for .NET only, where
    /// the per-thread allocation counter is exact and the shared array pool reports every rent and return.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketReceiveMemoryTests
    {
        private const int MiB = 1024 * 1024;

        // Bound on what the loop allocates for one stream read, whatever the read delivers: 440 bytes (#1146 test below).
        private const int StreamReadCost = 512;

        private static readonly Uri TestUri = new Uri("ws://localhost/receive-memory");

        // Guard only: it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        [Test]
        public void UnfragmentedMessage_AllocatesOnlyTheWebSocketMessage([Values(0, 20, 125)] int payloadSize)
        {
            long messageBytes = ThreadAllocations.PerRun(
                () => GC.KeepAlive(new WebSocketMessage(WebSocketMessageType.Binary, null, 0, null)));

            // The difference of two batch sizes drops what one stream read costs, whatever it delivers.
            long small = AllocatedPerRead(payloadSize, messagesPerRead: 50);
            long large = AllocatedPerRead(payloadSize, messagesPerRead: 100);
            double perMessage = (large - small) / 50.0;

            TestContext.WriteLine(
                $"[#1146] {payloadSize}-byte message: {perMessage} heap bytes per message (WebSocketMessage {messageBytes}), " +
                $"{small - 50 * perMessage} per stream read");
            Assert.AreEqual(messageBytes, perMessage, "heap bytes per received message");
        }

        /// <summary>Heap bytes the receive loop allocates for one stream read that delivers that many whole messages.</summary>
        private static long AllocatedPerRead(int payloadSize, int messagesPerRead)
        {
            const int reads = 40;
            const int warmupReads = 20;

            var payload = new byte[payloadSize];
            using var wire = new MemoryStream();
            for (int i = 0; i < messagesPerRead * reads; i++)
                ScriptedReceiveStream.AppendFrame(wire, 0x82, payload, 0, payload.Length);

            WebSocketConnection connection = null;
            int completedReads = 0;
            long start = 0;
            long smallest = long.MaxValue;

            // Runs on the loop's thread between two reads: everything since the previous call is the loop's work.
            void EndOfRead()
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                if (++completedReads > warmupReads)
                    smallest = Math.Min(smallest, allocated);

                for (int i = 0; i < messagesPerRead; i++)
                {
                    var receive = connection.ReceiveAsync(CancellationToken.None);
                    if (!receive.IsCompletedSuccessfully)
                        throw new InvalidOperationException("Every message of the read must already be queued.");

                    receive.Result.Dispose();
                }

                start = GC.GetAllocatedBytesForCurrentThread();
            }

            Receive(
                wire.ToArray(),
                (int)wire.Length / reads,
                messagesPerRead,
                c => connection = c,
                stream =>
                {
                    stream.OnFirstRead = () => start = GC.GetAllocatedBytesForCurrentThread();
                    stream.OnNextRead = EndOfRead;
                    stream.OnScriptConsumed = EndOfRead;
                },
                _ => Task.CompletedTask);

            Assert.AreEqual(reads, completedReads, "test premise: one read per batch");
            return smallest;
        }

        // The whole receive path: what the assembler alone holds is measured in WebSocketFragmentPeakMemoryTests.
        [TestCase(4 * MiB, 4096)]
        [TestCase(4 * MiB, 5000)]
        [TestCase(4 * MiB, 65535)]
        [TestCase(3 * MiB, 4096)]
        [TestCase(600 * 1024 + 300 * 1024, 3000)]
        [TestCase(2 * MiB + 1, 4096)]
        [TestCase(2 * MiB + 1, 5000)]
        public void FragmentedMessage_HoldsAtMostTwiceItsSize(int messageSize, int fragmentSize)
        {
            var payload = new byte[messageSize];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i * 31 + 7);

            using var meter = new HeldBytesMeter();
            int reads = 0;
            long maxPeak = 0;

            // Until a run is within the bound, at most 20 times: see the meter.
            for (int attempt = 0; attempt < 20 && (attempt == 0 || meter.Peak > maxPeak); attempt++)
            {
                reads = 1;
                Receive(
                    ScriptedReceiveStream.FragmentedMessage(payload, fragmentSize),
                    int.MaxValue,
                    1,
                    _ => { },
                    stream =>
                    {
                        stream.OnFirstRead = meter.StartOnThisThread;
                        stream.OnNextRead = () => reads++;
                        stream.OnScriptConsumed = meter.Stop;
                    },
                    async connection =>
                    {
                        using var guard = new CancellationTokenSource(Guard);
                        using var message = await connection.ReceiveAsync(guard.Token);
                        Assert.IsTrue(message.Data.Span.SequenceEqual(payload), "the payload differs");
                    });

                maxPeak = 2L * messageSize + reads * StreamReadCost;
            }

            TestContext.WriteLine(
                $"[#1096] {messageSize} bytes in {fragmentSize}-byte fragments: peak {meter.Peak} bytes rented and allocated " +
                $"({(double)meter.Peak / messageSize:0.000}x), {meter.Allocated} allocated, {meter.Rents} rents, {reads} reads");
            Assert.GreaterOrEqual(meter.Peak, messageSize, "test premise: the meter sees the arrays");
            Assert.LessOrEqual(meter.Peak, maxPeak, "peak bytes rented and allocated");
            Assert.LessOrEqual(meter.Rents, 40, "rents must not follow the fragment count");
        }

        private static void Receive(
            byte[] script,
            int maxRead,
            int queueCapacity,
            Action<WebSocketConnection> onConnection,
            Action<ScriptedReceiveStream> configure,
            Func<WebSocketConnection, Task> onConsumed)
        {
            AssertAsync.Run(async () =>
            {
                ScriptedReceiveStream stream = null;
                using var peer = new InMemoryWebSocketPeer(
                    inner => stream = new ScriptedReceiveStream(inner, script, maxRead));
                var connection = new WebSocketConnection();
                onConnection(connection);
                try
                {
                    var options = WebSocketReceiveBackpressureTests.CreateOptions(queueCapacity);

                    // Metrics snapshots are periodic, not per message, and wake their own worker.
                    options.MetricsUpdateMessageInterval = 0;
                    options.MetricsUpdateInterval = TimeSpan.Zero;
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None);
                    configure(stream);
                    stream.Start();
                    await stream.Consumed;
                    await onConsumed(connection);
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            });
        }
    }
}
#endif
