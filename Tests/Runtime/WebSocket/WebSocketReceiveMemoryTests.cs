#if NETCOREAPP
using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Memory of the receive path, measured through a real connection on the receive loop's own thread: heap bytes per
    /// message (#1146) and pooled bytes held at once for a fragmented message (#1096). Compiled for .NET only, where
    /// the per-thread allocation counter is exact and the shared array pool reports every rent and return.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketReceiveMemoryTests
    {
        private const int MiB = 1024 * 1024;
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

        // The shared pool's arrays are powers of two, and while the buffer doubles the old and the new array are held: the
        // peak is 1.5 times the last array. That is at most twice a message that fills 3/4 of the last array or more, and
        // less than three times any message (the last two cases: one byte more than the previous array).
        [TestCase(4 * MiB, 4096, 2)]
        [TestCase(4 * MiB, 5000, 2)]
        [TestCase(4 * MiB, 65535, 2)]
        [TestCase(3 * MiB, 4096, 2)]
        [TestCase(600 * 1024 + 300 * 1024, 3000, 2)]
        [TestCase(2 * MiB + 1, 4096, 3)]
        [TestCase(2 * MiB + 1, 5000, 3)]
        public void FragmentedMessage_PeakPooledBytes(int messageSize, int fragmentSize, int maxRatio)
        {
            var payload = new byte[messageSize];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i * 31 + 7);

            using var pool = new PooledBytesListener();
            Receive(
                ScriptedReceiveStream.FragmentedMessage(payload, fragmentSize),
                int.MaxValue,
                1,
                _ => { },
                stream =>
                {
                    stream.OnFirstRead = pool.StartOnThisThread;
                    stream.OnScriptConsumed = pool.Stop;
                },
                async connection =>
                {
                    using var guard = new CancellationTokenSource(Guard);
                    using var message = await connection.ReceiveAsync(guard.Token);
                    Assert.IsTrue(message.Data.Span.SequenceEqual(payload), "the payload differs");
                });

            TestContext.WriteLine(
                $"[#1096] {messageSize} bytes in {fragmentSize}-byte fragments: peak {pool.Peak} pooled bytes " +
                $"({(double)pool.Peak / messageSize:0.00}x), {pool.Rents} rents");
            Assert.GreaterOrEqual(pool.Peak, messageSize, "test premise: the listener sees the pool");
            Assert.LessOrEqual(pool.Peak, (long)maxRatio * messageSize, "peak pooled bytes");
            Assert.LessOrEqual(pool.Rents, 24, "rents must not follow the fragment count");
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

        /// <summary>Bytes of the shared array pool rented by one thread and not returned, from the pool's own events.</summary>
        private sealed class PooledBytesListener : EventListener
        {
            private const int BufferRented = 1;
            private const int BufferReturned = 3;

            private readonly Dictionary<int, int> _rented = new Dictionary<int, int>();
            private int _threadId;
            private long _held;

            public long Peak { get; private set; }

            public int Rents { get; private set; }

            public void StartOnThisThread() => Volatile.Write(ref _threadId, Environment.CurrentManagedThreadId);

            public void Stop() => Volatile.Write(ref _threadId, 0);

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "System.Buffers.ArrayPoolEventSource")
                    EnableEvents(source, EventLevel.Verbose);
            }

            // Runs on the thread that rents or returns.
            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (Environment.CurrentManagedThreadId != Volatile.Read(ref _threadId))
                    return;

                if (e.EventId == BufferRented)
                {
                    int size = (int)e.Payload[1];
                    _rented[(int)e.Payload[0]] = size;
                    _held += size;
                    Rents++;
                    Peak = Math.Max(Peak, _held);
                }
                else if (e.EventId == BufferReturned && _rented.Remove((int)e.Payload[0], out int size))
                {
                    _held -= size;
                }
            }
        }
    }
}
#endif
