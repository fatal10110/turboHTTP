using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Receive-side ownership and diagnostics: an atomic message Dispose (#1155), ReceiveAllAsync exclusivity taken
    /// per enumeration (#1111), the typed stream's single token and ConfigureAwait(false) (#1115), diagnostics raised
    /// outside the message lock (#1118) and keep-alive RTT matched to the echoed Ping (#1130).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketReceiveTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/receive");

        // Guard only: every awaited step finishes long before this; it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        // A blocked handler's own safety bound: longer than Guard, so the guard fails the test first. The test
        // releases the handler explicitly on every path.
        private static readonly TimeSpan HandlerBound = TimeSpan.FromSeconds(60);

        [Test]
        public void MessageDispose_Twice_ReturnsBufferOnceAndLeavesEmptyPayload()
        {
            var before = ByteArrayPool.GetDiagnostics();
            var message = new WebSocketMessage(WebSocketMessageType.Binary, ByteArrayPool.Rent(16), 16, null);
            Assert.AreEqual(16, message.Length);

            message.Dispose();
            message.Dispose();

            var after = ByteArrayPool.GetDiagnostics();
            Assert.AreEqual(after.RentCount - before.RentCount, after.ReturnCount - before.ReturnCount);
            Assert.AreEqual(0, message.Length);
            Assert.IsTrue(message.Data.IsEmpty);
        }

        [Test]
        public void MessageDispose_ConcurrentCalls_ReturnBufferExactlyOnce()
        {
            // Two threads dispose the same messages in the same order. The trailing thread only meets disposed
            // messages, which is cheaper, so it catches up and both claim the same message at once on many
            // iterations. The pool counters expose a second return of an array.
            const int Count = 100000;
            var messages = new WebSocketMessage[Count];
            var before = ByteArrayPool.GetDiagnostics();
            for (int i = 0; i < Count; i++)
                messages[i] = new WebSocketMessage(WebSocketMessageType.Binary, ByteArrayPool.Rent(16), 16, null);

            int start = 0;
            ThreadStart disposeAll = () =>
            {
                while (Volatile.Read(ref start) == 0)
                {
                    // Spin: both threads leave this loop within the same few hundred nanoseconds.
                }

                for (int i = 0; i < messages.Length; i++)
                    messages[i].Dispose();
            };

            var first = new Thread(disposeAll) { IsBackground = true };
            var second = new Thread(disposeAll) { IsBackground = true };
            first.Start();
            second.Start();
            Volatile.Write(ref start, 1);
            Assert.IsTrue(first.Join(Guard), "The first disposing thread did not finish.");
            Assert.IsTrue(second.Join(Guard), "The second disposing thread did not finish.");

            var after = ByteArrayPool.GetDiagnostics();
            Assert.AreEqual(
                after.RentCount - before.RentCount,
                after.ReturnCount - before.ReturnCount,
                "Every rented payload buffer must be returned exactly once.");
            for (int i = 0; i < Count; i++)
            {
                Assert.AreEqual(0, messages[i].Length);
                Assert.IsTrue(messages[i].Data.IsEmpty);
            }
        }

        [Test]
        public void ReceiveAllAsync_NotEnumerated_DoesNotBlockReceiveAsync()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None).ConfigureAwait(false);

                // Created, never enumerated: it holds nothing (#1111).
                _ = client.ReceiveAllAsync(CancellationToken.None);
                _ = client.ReceiveAllAsync(CancellationToken.None);

                await peer.SendTextAsync("after").ConfigureAwait(false);
                using (var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false))
                    Assert.AreEqual("after", message.Text);
            });
        }

        [Test]
        public void ReceiveAllAsync_SecondEnumerator_RejectedAtGetAsyncEnumerator_UntilHolderDisposes()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None).ConfigureAwait(false);

                var sequence = client.ReceiveAllAsync(CancellationToken.None);
                var holder = sequence.GetAsyncEnumerator();

                // The same sequence and a fresh one are both rejected while the holder is live.
                Assert.Throws<InvalidOperationException>(() => sequence.GetAsyncEnumerator());
                var other = client.ReceiveAllAsync(CancellationToken.None);
                Assert.Throws<InvalidOperationException>(() => other.GetAsyncEnumerator());
                AssertAsync.ThrowsAsync<InvalidOperationException, WebSocketMessage>(
                    () => client.ReceiveAsync(CancellationToken.None));

                // The rejected starts did not clear the holder's flag.
                Assert.Throws<InvalidOperationException>(() => other.GetAsyncEnumerator());

                await peer.SendTextAsync("one").ConfigureAwait(false);
                Assert.IsTrue(await holder.MoveNextAsync().ConfigureAwait(false));
                using (holder.Current)
                    Assert.AreEqual("one", holder.Current.Text);

                await holder.DisposeAsync().ConfigureAwait(false);

                await peer.SendTextAsync("two").ConfigureAwait(false);
                using (var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false))
                    Assert.AreEqual("two", message.Text);

                // A sequence can be enumerated again once its earlier enumerator is disposed.
                await using var again = sequence.GetAsyncEnumerator();
                await peer.SendTextAsync("three").ConfigureAwait(false);
                Assert.IsTrue(await again.MoveNextAsync().ConfigureAwait(false));
                using (again.Current)
                    Assert.AreEqual("three", again.Current.Text);
            });
        }

        [Test]
        public void ReceiveAllAsync_StartWhileReceivePending_RejectedAndHoldsNothing()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None).ConfigureAwait(false);

                var sequence = client.ReceiveAllAsync(CancellationToken.None);
                var pending = client.ReceiveAsync(CancellationToken.None).AsTask();

                Assert.Throws<InvalidOperationException>(() => sequence.GetAsyncEnumerator());

                await peer.SendTextAsync("pending").ConfigureAwait(false);
                using (var message = await WithGuard(pending, "The pending receive did not complete.").ConfigureAwait(false))
                    Assert.AreEqual("pending", message.Text);

                // The rejected start released its flag: both receive paths work again.
                await using (var enumerator = sequence.GetAsyncEnumerator())
                {
                    await peer.SendTextAsync("enumerated").ConfigureAwait(false);
                    Assert.IsTrue(await enumerator.MoveNextAsync().ConfigureAwait(false));
                    using (enumerator.Current)
                        Assert.AreEqual("enumerated", enumerator.Current.Text);
                }

                await peer.SendTextAsync("received").ConfigureAwait(false);
                using (var message = await client.ReceiveAsync(CancellationToken.None).ConfigureAwait(false))
                    Assert.AreEqual("received", message.Text);
            });
        }

        [Test]
        public void TypedReceiveAllAsync_DoesNotPostContinuationToCallerContext()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, CreateOptions(), CancellationToken.None).ConfigureAwait(false);

                // The first MoveNextAsync starts on a thread whose context counts posts; the message arrives later.
                var context = new CountingSynchronizationContext();
                var previous = SynchronizationContext.Current;
                IAsyncEnumerator<string> enumerator;
                ValueTask<bool> moveNext;
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    enumerator = client
                        .ReceiveAllAsync(RawStringSerializer.Instance, CancellationToken.None)
                        .GetAsyncEnumerator();
                    moveNext = enumerator.MoveNextAsync();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }

                try
                {
                    await peer.SendTextAsync("typed").ConfigureAwait(false);
                    Assert.IsTrue(await WithGuard(moveNext.AsTask(), "The typed stream yielded nothing.")
                        .ConfigureAwait(false));
                    Assert.AreEqual("typed", enumerator.Current);
                }
                finally
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                Assert.AreEqual(0, context.PostCount, "The typed stream resumed on the caller's SynchronizationContext.");
            });
        }

        [Test]
        public void AsyncEnumerable_SameTokenTwice_PassesItWithoutLinking()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                CancellationToken observed = default;
                int acquired = 0, released = 0;
                var message = new WebSocketMessage(WebSocketMessageType.Text, null, 0, string.Empty, returnToPool: false);
                var sequence = new WebSocketAsyncEnumerable(
                    token =>
                    {
                        observed = token;
                        return new ValueTask<WebSocketMessage>(message);
                    },
                    () => acquired++,
                    () => released++,
                    cts.Token);

                await using (var enumerator = sequence.GetAsyncEnumerator(cts.Token))
                {
                    Assert.IsTrue(await enumerator.MoveNextAsync().ConfigureAwait(false));
                    Assert.AreEqual(cts.Token, observed, "The same token twice must not be wrapped in a linked source.");
                }

                Assert.AreEqual(1, acquired);
                Assert.AreEqual(1, released);
            });
        }

        [Test]
        public void SlowMetricsHandler_DoesNotHoldMessageLock()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                var options = CreateOptions();
                options.MetricsUpdateMessageInterval = 1;
                var connection = new WebSocketConnection();
                using var release = new ManualResetEventSlim(false);
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int blocked = 0;
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);
                    connection.MetricsUpdated += (_, metrics) =>
                    {
                        if (metrics.MessagesSent < 1 || Interlocked.Exchange(ref blocked, 1) != 0)
                            return;

                        entered.TrySetResult(true);
                        release.Wait(HandlerBound);
                    };

                    var first = Task.Run(() => connection.SendTextAsync("first", CancellationToken.None));
                    await WithGuard(entered.Task, "The metrics handler was never raised.").ConfigureAwait(false);

                    // The first sender is still inside the handler: a second sender must not wait for it.
                    var second = Task.Run(() => connection.SendTextAsync("second", CancellationToken.None));
                    await WithGuard(second, "A slow MetricsUpdated handler held the message lock.").ConfigureAwait(false);

                    release.Set();
                    await WithGuard(first, "The first send did not complete.").ConfigureAwait(false);

                    var frame1 = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    var frame2 = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Text, frame1.Opcode);
                    Assert.AreEqual(WebSocketOpcode.Text, frame2.Opcode);
                }
                finally
                {
                    release.Set();
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void KeepAlivePong_BeforeMetricsHandlerReturns_RecordsRttForEchoedCounterOnly()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer { AnswerPings = false };
                var options = CreateOptions();
                options.PingInterval = TimeSpan.FromMilliseconds(50);
                options.PongTimeout = TimeSpan.FromSeconds(30);
                options.EnableHealthMonitoring = true;
                options.MetricsUpdateMessageInterval = 0;
                options.MetricsUpdateInterval = TimeSpan.FromTicks(1);

                var connection = new WebSocketConnection();
                using var release = new ManualResetEventSlim(false);
                var keepAliveHandlerEntered =
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var healthAfterPong = new WebSocketHealthSnapshot?[3];
                int blocked = 0;
                try
                {
                    connection.MetricsUpdated += (sender, metrics) =>
                    {
                        long pongs = metrics.PongsReceived;
                        if (pongs >= 1 && pongs <= 2)
                        {
                            // Raised by the receive loop after the pong was handled.
                            lock (healthAfterPong)
                                healthAfterPong[pongs] = sender.Health;
                            return;
                        }

                        if (pongs == 0 && metrics.PingsSent == 1 && Interlocked.Exchange(ref blocked, 1) == 0)
                        {
                            // The keep-alive loop raises this right after the first Ping; it stays here until the
                            // pongs below were handled, so nothing after the raise has run yet.
                            keepAliveHandlerEntered.TrySetResult(true);
                            release.Wait(HandlerBound);
                        }
                    };

                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);

                    var ping = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Ping, ping.Opcode);
                    Assert.AreEqual(8, ping.Payload.Length);
                    await WithGuard(keepAliveHandlerEntered.Task, "The keep-alive metrics raise never ran.")
                        .ConfigureAwait(false);

                    // A Pong that does not echo the Ping's counter is no RTT measurement.
                    var foreign = (byte[])ping.Payload.Clone();
                    foreign[0] ^= 0xFF;
                    await peer.SendFrameAsync(WebSocketOpcode.Pong, foreign, fin: true).ConfigureAwait(false);
                    var afterForeign = await WaitForHealthAsync(healthAfterPong, 1).ConfigureAwait(false);
                    Assert.AreEqual(TimeSpan.Zero, afterForeign.CurrentRtt, "A foreign Pong produced an RTT sample.");

                    // The echo arrives while the keep-alive loop is still inside the handler.
                    await peer.SendFrameAsync(WebSocketOpcode.Pong, ping.Payload, fin: true).ConfigureAwait(false);
                    var afterEcho = await WaitForHealthAsync(healthAfterPong, 2).ConfigureAwait(false);
                    Assert.Greater(
                        afterEcho.CurrentRtt,
                        TimeSpan.Zero,
                        "The echoed Pong arrived before the keep-alive loop finished and got no RTT sample.");
                }
                finally
                {
                    release.Set();
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = TimeSpan.FromSeconds(2),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero
            };
        }

        private static async Task<WebSocketHealthSnapshot> WaitForHealthAsync(WebSocketHealthSnapshot?[] slots, int index)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                lock (slots)
                {
                    if (slots[index].HasValue)
                        return slots[index].Value;
                }

                if (deadline.Elapsed > Guard)
                    Assert.Fail("Pong " + index + " was never handled.");

                // Polling a predicate under a deadline, not a sleep used as synchronization.
                await Task.Delay(5).ConfigureAwait(false);
            }
        }

        private static async Task WithGuard(Task task, string message)
        {
            var completed = await Task.WhenAny(task, Task.Delay(Guard)).ConfigureAwait(false);
            if (completed != task)
                Assert.Fail(message);
            await task.ConfigureAwait(false);
        }

        private static async Task<T> WithGuard<T>(Task<T> task, string message)
        {
            await WithGuard((Task)task, message).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }

        private sealed class CountingSynchronizationContext : SynchronizationContext
        {
            private int _postCount;

            public int PostCount => Volatile.Read(ref _postCount);

            public override void Post(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref _postCount);
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                d(state);
            }
        }
    }
}
