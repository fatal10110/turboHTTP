using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// A request cancelled while it waits for a stream slot leaves the queue exactly once (#1929), whichever of
    /// the cancellation and the grant comes first, and the slot (RFC 9113 Section 5.1.2) is not lost.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void AdmissionCancel_GrantWinsTheRace_WaiterLeavesOnceAndSlotIsReturned()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var (first, firstId) = await OpenCountedStreamAsync(conn, serverCodec, firstCts.Token);

                using var queuedCts = new CancellationTokenSource();
                var queued = SendForOrderTestAsync(conn, HttpMethod.GET, "/queued", queuedCts.Token);
                Assert.AreEqual(1, conn.QueuedAdmissionCount);

                Exception cancelFault = null;
                var canceller = new Thread(() =>
                {
                    try
                    {
                        queuedCts.Cancel();
                    }
                    catch (Exception ex)
                    {
                        cancelFault = ex;
                    }
                });
                canceller.IsBackground = true;
                lock (GetStreamCreateLock(conn))
                {
                    // The cancellation callback runs and waits for the lock; the freed slot goes to the waiter.
                    canceller.Start();
                    Assert.IsTrue(
                        SpinWait.SpinUntil(
                            () => (canceller.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)),
                        "the cancellation did not reach the lock");
                    Assert.IsTrue(conn.RemoveActiveStream(firstId, GetActiveStreams(conn)[firstId]));
                    Assert.AreEqual(0, conn.QueuedAdmissionCount, "granted");
                }

                Assert.IsTrue(canceller.Join(TimeSpan.FromSeconds(5)));
                Assert.IsNull(cancelFault, "the callback found its waiter already gone");
                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(() => queued);
                Assert.AreEqual(0, conn.QueuedAdmissionCount);
                Assert.IsTrue(conn.HasFreeStreamSlot, "the granted slot came back");

                var (next, nextId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                Assert.AreEqual(firstId + 2, nextId, "the cancelled request took no stream id");
                Assert.IsFalse(conn.HasFreeStreamSlot, "the slot came back once, not twice");
                await EndCountedStreamAsync(serverCodec, nextId, next, cts.Token);

                // The first request lost its stream above: its own token ends it.
                firstCts.Cancel();
                await TestHelpers.AssertThrowsInstanceOfAsync<Exception>(() => first);
            });
        }

        [Test]
        public void AdmissionCancel_BeforeTheGrant_SlotGoesToTheNextWaiter()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                var (first, firstId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);

                using var queuedCts = new CancellationTokenSource();
                var queued = SendForOrderTestAsync(conn, HttpMethod.GET, "/queued", queuedCts.Token);
                var next = SendForOrderTestAsync(conn, HttpMethod.GET, "/next", cts.Token);
                Assert.AreEqual(2, conn.QueuedAdmissionCount);

                queuedCts.Cancel();
                Assert.AreEqual(1, conn.QueuedAdmissionCount);
                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(() => queued);

                await EndCountedStreamAsync(serverCodec, firstId, first, cts.Token);
                int nextId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                Assert.AreEqual(firstId + 2, nextId);
                Assert.AreEqual(0, conn.QueuedAdmissionCount);
                await EndCountedStreamAsync(serverCodec, nextId, next, cts.Token);
                Assert.IsTrue(conn.HasFreeStreamSlot);
            });
        }

#if NETCOREAPP
        // What the calling thread allocates until a request waits for a slot (.NET 8, DEBUG build).
        private const long QueuedRequestBudgetBytes = 2368;

        [Test]
        public void AdmissionWait_QueuedRequest_StaysWithinBudget()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(30000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                var (first, firstId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);

                const int warmupRuns = 20;
                var samples = new long[101];
                for (int i = -warmupRuns; i < samples.Length; i++)
                {
                    using var queuedCts = new CancellationTokenSource();
                    var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/queued"));
                    var context = new RequestContext(request);
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    var queued = conn.SendRequestAsync(request, context, queuedCts.Token);
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                    Assert.AreEqual(1, conn.QueuedAdmissionCount);
                    if (i >= 0)
                        samples[i] = allocated;

                    queuedCts.Cancel();
                    await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(() => queued.AsTask());
                }

                Array.Sort(samples);
                long bytes = samples[samples.Length / 2];
                TestContext.WriteLine("[#1929][Allocation] h2 request queued for a stream slot=" + bytes);
                Assert.LessOrEqual(bytes, QueuedRequestBudgetBytes);
                await EndCountedStreamAsync(serverCodec, firstId, first, cts.Token);
            });
        }
#endif

        private static object GetStreamCreateLock(Http2Connection conn)
        {
            var field = typeof(Http2Connection).GetField(
                "_streamCreateLock", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return field.GetValue(conn);
        }
    }
}
