using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1112: with <see cref="WebSocketConnectionOptions.DeliverPooledMessages"/> an <c>OnMessage</c> handler gets the
    /// pooled message itself, valid until it returns, and an event-only consumer leaves nothing in the pull queue.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketPooledDeliveryTests
    {
        private const int PayloadSize = 1000;
        private static readonly Uri TestUri = new Uri("ws://localhost/pooled-delivery");

        // Guard only: it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [Test]
        public void Pump_EventOnly_HandsOverThePooledArray_AndReturnsItOnceBeforeTheNextMessage([Values] bool handlerThrows)
        {
            var errors = new List<WebSocketException>();
            var receiver = new WebSocketReceiveFrontEnd(() => { }, null, errors.Add);
            var queue = WebSocketMessageQueue.Create(new WebSocketConnectionOptions());
            receiver.ReplaceQueue(queue);

            byte[] sent = null;
            var delivered = new List<WebSocketMessage>();
            receiver.AddHandler(message =>
            {
                delivered.Add(message);
                Assert.IsTrue(MemoryMarshal.TryGetArray(message.Data, out var data));
                Assert.AreSame(sent, data.Array, "the handler reads the pooled array, not a copy");
                Assert.AreEqual(PayloadSize, message.Length);
                if (handlerThrows)
                    throw new InvalidOperationException("handler");
            });

            const int messages = 5;
            long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
            int produced = 0;
            var pump = receiver.PumpAsync(
                _ =>
                {
                    Assert.AreEqual(baseline, ByteArrayPool.GetDiagnostics().ActiveCount, "pooled arrays outstanding");
                    if (produced++ == messages)
                        throw new WebSocketException(WebSocketError.ConnectionClosed, "end");

                    sent = ByteArrayPool.Rent(PayloadSize);
                    return new ValueTask<WebSocketMessage>(
                        new WebSocketMessage(WebSocketMessageType.Binary, sent, PayloadSize, text: null));
                },
                queue,
                deliverPooledMessages: true,
                onMessageReceived: null,
                CancellationToken.None);

            // The source completes synchronously, so the whole pump ran on this thread.
            Assert.IsTrue(pump.IsCompleted);
            Assert.AreEqual(messages, delivered.Count);
            Assert.AreEqual(baseline, ByteArrayPool.GetDiagnostics().ActiveCount);
            Assert.AreEqual(0, receiver.QueuedCount, "nothing is parked in the pull queue");
            Assert.AreEqual(handlerThrows ? messages : 0, errors.Count);
            foreach (var message in delivered)
                Assert.IsTrue(message.Data.IsEmpty, "released after the handler returned");
        }

#if NETCOREAPP
        [Test]
        public void Pump_EventOnly_AllocatesNoPayloadCopy()
        {
            long copying = AllocatedPerMessage(deliverPooledMessages: false);
            long pooled = AllocatedPerMessage(deliverPooledMessages: true);

            TestContext.WriteLine($"[#1112] {PayloadSize}-byte message: {pooled} heap bytes, {copying} with the copy");
            Assert.GreaterOrEqual(copying, PayloadSize, "Test premise: the default mode copies the payload.");
            Assert.Less(pooled, 256);
        }

        /// <summary>Heap bytes of one message through the pump, the test's own <see cref="WebSocketMessage"/> included.</summary>
        private static long AllocatedPerMessage(bool deliverPooledMessages)
        {
            const int warmup = 50;
            const int measured = 200;
            var receiver = new WebSocketReceiveFrontEnd(() => { }, null, _ => { });
            var queue = WebSocketMessageQueue.Create(new WebSocketConnectionOptions { ReceiveQueueCapacity = 4 });
            receiver.ReplaceQueue(queue);
            receiver.AddHandler(_ => { });

            int produced = 0;
            long start = 0;
            long allocated = 0;
            var pump = receiver.PumpAsync(
                _ =>
                {
                    if (produced == warmup)
                        start = GC.GetAllocatedBytesForCurrentThread();
                    if (produced++ == warmup + measured)
                    {
                        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                        throw new WebSocketException(WebSocketError.ConnectionClosed, "end");
                    }

                    return new ValueTask<WebSocketMessage>(new WebSocketMessage(
                        WebSocketMessageType.Binary, ByteArrayPool.Rent(PayloadSize), PayloadSize, text: null));
                },
                queue,
                deliverPooledMessages,
                onMessageReceived: null,
                CancellationToken.None);

            Assert.IsTrue(pump.IsCompleted);
            receiver.CompleteAndDrain(null);
            return allocated / measured;
        }
#endif

        [Test]
        public void Client_EventOnly_ParksNothing_AndKeepsOnlyTheText([Values] bool resilient)
        {
            AssertAsync.Run(async () =>
            {
                const int messages = 50;
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                using (var peer = new InMemoryWebSocketPeer())
                {
                    await using var client = CreateClient(peer, resilient, out var receiver);
                    var delivered = new List<WebSocketMessage>();
                    var done = NewSignal();
                    int validInHandler = 0;
                    client.OnMessage += message =>
                    {
                        // The text is ASCII, so its length is the payload's.
                        if (message.Data.Length == message.Text.Length)
                            validInHandler++;
                        delivered.Add(message);
                    };
                    client.OnMessage += _ =>
                    {
                        if (delivered.Count == messages)
                            done.TrySetResult(true);
                    };

                    await client.ConnectAsync(TestUri, PooledOptions(), CancellationToken.None);
                    await peer.SendManyTextAsync(messages);
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(done.Task, Guard, "OnMessage stalled.");

                    Assert.AreEqual(messages, validInHandler);
                    Assert.AreEqual(0, receiver.QueuedCount, "nothing is parked in the pull queue");
                    Assert.AreEqual(0, receiver.QueuedBytes);
                    Assert.IsTrue(
                        SpinWait.SpinUntil(() => delivered[messages - 1].Data.IsEmpty, Guard),
                        "the last message is released once the handlers returned");
                    for (int i = 0; i < messages; i++)
                    {
                        Assert.IsTrue(delivered[i].Data.IsEmpty, "released");
                        Assert.AreEqual("m" + i, delivered[i].Text, "the text outlives the buffer");
                    }
                }

                AssertPoolBalanced(baseline);
            });
        }

        [Test]
        public void Client_PullConsumer_GetsItsOwnCopyFromItsFirstReceiveOn([Values] bool resilient)
        {
            AssertAsync.Run(async () =>
            {
                long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
                using (var peer = new InMemoryWebSocketPeer())
                {
                    await using var client = CreateClient(peer, resilient, out var receiver);
                    int raised = 0;
                    var early = NewSignal();
                    var all = NewSignal();
                    client.OnMessage += _ =>
                    {
                        int count = Interlocked.Increment(ref raised);
                        if (count == 1)
                            early.TrySetResult(true);
                        if (count == 3)
                            all.TrySetResult(true);
                    };

                    await client.ConnectAsync(TestUri, PooledOptions(), CancellationToken.None);
                    await peer.SendTextAsync("early");
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(early.Task, Guard, "OnMessage stalled.");

                    using var guard = new CancellationTokenSource(Guard);
                    var first = client.ReceiveAsync(guard.Token);
                    await peer.SendTextAsync("first");
                    using var firstMessage = await first;
                    Assert.AreEqual("first", firstMessage.Text, "a message from before the first receive is not queued");

                    // No receive is pending now: the consumer exists, so the message waits for it.
                    await peer.SendTextAsync("second");
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(all.Task, Guard, "OnMessage stalled.");
                    using var secondMessage = await client.ReceiveAsync(guard.Token);
                    Assert.AreEqual("second", secondMessage.Text);
                    Assert.AreEqual("second".Length, secondMessage.Data.Length, "the copy outlives the handlers");
                    Assert.AreEqual("first".Length, firstMessage.Data.Length);
                }

                AssertPoolBalanced(baseline);
            });
        }

        [Test]
        public void Client_PullOnly_KeepsEveryMessage()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, PooledOptions(), CancellationToken.None);
                await peer.SendManyTextAsync(20);

                using var guard = new CancellationTokenSource(Guard);
                for (int i = 0; i < 20; i++)
                {
                    using var message = await client.ReceiveAsync(guard.Token);
                    Assert.AreEqual("m" + i, message.Text);
                    Assert.AreEqual(message.Text.Length, message.Data.Length);
                }
            });
        }

        [Test]
        public void Client_Default_HandlerMayKeepTheMessage()
        {
            AssertAsync.Run(async () =>
            {
                Assert.IsFalse(new WebSocketConnectionOptions().DeliverPooledMessages);
                Assert.IsTrue(PooledOptions().Clone().DeliverPooledMessages);

                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                var kept = new TaskCompletionSource<WebSocketMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                var next = NewSignal();
                client.OnMessage += message =>
                {
                    if (!kept.TrySetResult(message))
                        next.TrySetResult(true);
                };

                await client.ConnectAsync(
                    TestUri, WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4), CancellationToken.None);
                await peer.SendManyTextAsync(2);
                await WebSocketReceiveBackpressureTests.WaitWithTimeout(next.Task, Guard, "OnMessage stalled.");

                var first = await kept.Task;
                CollectionAssert.AreEqual(new[] { (byte)'m', (byte)'0' }, first.Data.ToArray());
            });
        }

        [Test]
        public void SharedBuffer_IsReturnedOnce_WhenItsLastMessageIsDisposed([Values] bool originalFirst)
        {
            long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;
            var original = new WebSocketMessage(WebSocketMessageType.Binary, ByteArrayPool.Rent(PayloadSize), PayloadSize, null);
            var shared = original.ShareBuffer();
            var first = originalFirst ? original : shared;
            var last = originalFirst ? shared : original;
            Assert.IsTrue(original.Data.Equals(shared.Data), "one buffer, no copy");

            first.Dispose();
            first.Dispose();
            Assert.AreEqual(baseline + 1, ByteArrayPool.GetDiagnostics().ActiveCount, "still held");
            Assert.AreEqual(PayloadSize, last.Data.Length);

            last.Dispose();
            last.Dispose();
            Assert.AreEqual(baseline, ByteArrayPool.GetDiagnostics().ActiveCount, "returned once");
            Assert.AreEqual(0, original.ShareBuffer().Length, "a disposed message has nothing to share");
        }

        [Test]
        public void SharedBuffer_TakeArray_HandsOverAnUnpooledArrayOnlyToItsLastHolder()
        {
            var payload = new byte[] { 1, 2, 3 };
            var original = new WebSocketMessage(WebSocketMessageType.Binary, payload, 3, null, returnToPool: false);
            var shared = original.ShareBuffer();

            var copy = shared.TakeArray();
            Assert.AreNotSame(payload, copy, "the original still reads the array");
            CollectionAssert.AreEqual(payload, copy);
            Assert.AreSame(payload, original.TakeArray());

            // As after the client's release: the bridge's message is the last holder.
            original = new WebSocketMessage(WebSocketMessageType.Binary, payload, 3, null, returnToPool: false);
            shared = original.ShareBuffer();
            original.Dispose();
            Assert.AreSame(payload, shared.TakeArray());
        }

        private static IWebSocketClient CreateClient(
            InMemoryWebSocketPeer peer, bool resilient, out WebSocketReceiveFrontEnd receiver)
        {
            if (resilient)
            {
                var resilientClient = new ResilientWebSocketClient(peer);
                receiver = resilientClient.Receiver;
                return resilientClient;
            }

            var client = new WebSocketClient(peer);
            receiver = client.Receiver;
            return client;
        }

        private static WebSocketConnectionOptions PooledOptions()
        {
            var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 4);
            options.DeliverPooledMessages = true;
            return options;
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void AssertPoolBalanced(long baseline)
        {
            // A buffer returned twice would leave the count below the baseline.
            Assert.IsTrue(
                SpinWait.SpinUntil(() => ByteArrayPool.GetDiagnostics().ActiveCount == baseline, Guard),
                "pooled arrays outstanding: " + (ByteArrayPool.GetDiagnostics().ActiveCount - baseline));
        }
    }
}
