using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #722: the end of an HTTP/2 response body is a read result, not an exception that is thrown and caught
    /// inside the transport. A failed body still reports its error to the reader.
    /// Two checks: the step that waits for the next chunk returns the end as a result (every runtime), and no
    /// exception is raised at all (only where the runtime raises FirstChanceException: .NET, not Mono or IL2CPP).
    /// </summary>
    [TestFixture]
    public sealed class Http2ResponseBodyEndOfBodyTests
    {
        [Test]
        public void ReadToEnd_QueuedBody_ThrowsNoException()
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                body.Enqueue(1, 2, 3);
                body.Source.Complete();

                using var thrown = FirstChanceRecorder.Start();
                var buffer = new byte[8];
                Assert.AreEqual(3, await body.Source.ReadAsync(buffer, CancellationToken.None));
                await AssertEndIsAResultAsync(body.Source.ReadNextChunkAsync(CancellationToken.None).AsTask());
                Assert.AreEqual(0, await body.Source.ReadAsync(buffer, CancellationToken.None));
                Assert.AreEqual(0, await body.Source.ReadAsync(buffer, CancellationToken.None), "the end repeats");
                thrown.AssertNone();
            });
        }

        [TestCase(0)]
        [TestCase(60000)]
        public void PendingRead_EndedByComplete_ReturnsZeroWithoutAnException(int idleTimeoutMs)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture(idleTimeoutMs);
                using var thrown = FirstChanceRecorder.Start();
                var pending = body.Source.ReadAsync(new byte[8], CancellationToken.None).AsTask();
                Assert.IsFalse(pending.IsCompleted, "a read on an empty open body waits");

                body.Source.Complete();

                Assert.AreEqual(0, await pending);

                using var second = new Http2ResponseBodyFixture(idleTimeoutMs);
                var next = second.Source.ReadNextChunkAsync(CancellationToken.None).AsTask();
                Assert.IsFalse(next.IsCompleted, "the wait for a chunk of an empty open body is pending");

                second.Source.Complete();

                await AssertEndIsAResultAsync(next);
                thrown.AssertNone();
            });
        }

        [TestCase(BodyEnd.Complete)]
        [TestCase(BodyEnd.Fault)]
        [TestCase(BodyEnd.Dispose)]
        public void BodyEnds_BeforeOrDuringARead_GivesTheSameOutcome(BodyEnd end)
        {
            AssertAsync.Run(async () =>
            {
                using (var body = new Http2ResponseBodyFixture())
                {
                    var pending = Read(body);
                    Assert.IsFalse(pending.IsCompleted, "a read on an empty open body waits");
                    await EndAsync(body, end);
                    await AssertOutcomeAsync(pending, end);
                    await AssertOutcomeAsync(Read(body), end);
                }

                using (var body = new Http2ResponseBodyFixture())
                {
                    await EndAsync(body, end);
                    await AssertOutcomeAsync(Read(body), end);
                }
            });
        }

        [TestCase(BodyEnd.Complete)]
        [TestCase(BodyEnd.Fault)]
        [TestCase(BodyEnd.Dispose)]
        public void DataThenEnd_WhileAReadWaits_DeliversTheDataFirst(BodyEnd end)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                var pending = Read(body);
                body.Enqueue(1, 2, 3);

                if (end == BodyEnd.Dispose)
                {
                    // A dispose may take the chunk back before the woken reader copied it: data or disposed.
                    await EndAsync(body, end);
                    try
                    {
                        Assert.AreEqual(3, await pending);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                else
                {
                    await EndAsync(body, end);
                    Assert.AreEqual(3, await pending);
                }

                await AssertOutcomeAsync(Read(body), end);
            });
        }

        [TestCase(BodyEnd.Complete, true)]
        [TestCase(BodyEnd.Complete, false)]
        [TestCase(BodyEnd.Fault, true)]
        [TestCase(BodyEnd.Fault, false)]
        [TestCase(BodyEnd.Dispose, true)]
        [TestCase(BodyEnd.Dispose, false)]
        public void CancelAndEnd_OfAPendingRead_TheFirstOneDecides(BodyEnd end, bool cancelFirst)
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                using var cts = new CancellationTokenSource();
                var pending = Read(body, cts.Token);
                if (cancelFirst)
                {
                    cts.Cancel();
                    await EndAsync(body, end);
                    AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () => await pending);
                }
                else
                {
                    await EndAsync(body, end);
                    cts.Cancel();
                    await AssertOutcomeAsync(pending, end);
                }

                await AssertOutcomeAsync(Read(body), end);
            });
        }

        [Test]
        public void FaultedBody_DeliversQueuedDataBeforeTheFault()
        {
            AssertAsync.Run(async () =>
            {
                using var body = new Http2ResponseBodyFixture();
                body.Enqueue(1, 2, 3);
                await EndAsync(body, BodyEnd.Fault);

                Assert.AreEqual(3, await Read(body));
                await AssertOutcomeAsync(Read(body), BodyEnd.Fault);
            });
        }

        [Test]
        public void DetachAfterComplete_BeforeTheWokenReadContinues_TheReadEndsOrIsDisposed()
        {
            // Complete wakes the read on the pool, and the detach takes the body before or after that read checks
            // how the body ended. Nothing orders the two, so each round accepts both results. A read that lost
            // the body must fail as disposed: a plain InvalidOperationException fails the test.
            const int Rounds = 2000;
            AssertAsync.Run(async () =>
            {
                var disposed = 0;
                for (var i = 0; i < Rounds; i++)
                {
                    using var body = new Http2ResponseBodyFixture();
                    var pending = Read(body);
                    Assert.IsFalse(pending.IsCompleted, "a read on an empty open body waits");

                    body.Source.Complete();
                    Assert.IsTrue(body.Source.TryDetachBufferedBody(out _), "round " + i);

                    try
                    {
                        Assert.AreEqual(0, await pending, "round " + i);
                    }
                    catch (ObjectDisposedException)
                    {
                        disposed++;
                    }
                }

                TestContext.WriteLine("[#722] reads that lost the body to the detach: " + disposed + " of " + Rounds);
            });
        }

#if NETCOREAPP
        // .NET only: the per-thread allocation counter is exact there. A measurement, not a gate: the segment
        // reuse it shows is asserted by Http2ResponseBodySegmentReturnTests. The median, because segments that
        // earlier tests left in the shared pool make single bodies cheaper.
        [Test]
        public void ReadToEnd_OneQueuedDataFrame_ReportsBytesPerResponse()
        {
            const int Responses = 200;
            var buffer = new byte[8];
            var payload = new byte[] { 1, 2, 3 };
            var bytes = new long[Responses];
            for (var i = 0; i < Responses; i++)
            {
                using var body = new Http2ResponseBodyFixture(idleTimeoutMs: 0, createSource: false);
                var start = GC.GetAllocatedBytesForCurrentThread();
                body.CreateSource(null);
                body.Source.TryEnqueueData(payload, 0, payload.Length, flowControlledLength: 0);
                body.Source.Complete();
                var first = body.Source.ReadAsync(buffer, CancellationToken.None);
                Assert.IsTrue(first.IsCompleted);
                var end = body.Source.ReadAsync(buffer, CancellationToken.None);
                Assert.IsTrue(end.IsCompleted);
                var total = first.Result + end.Result; // blocking-ok: completed reads
                bytes[i] = GC.GetAllocatedBytesForCurrentThread() - start;
                Assert.AreEqual(3, total);
            }

            Array.Sort(bytes);
            TestContext.WriteLine("[#735] median bytes per one-DATA-frame response body: " + bytes[Responses / 2]);
        }
#endif

        public enum BodyEnd
        {
            Complete,
            Fault,
            Dispose
        }

        private static readonly UHttpException s_fault =
            new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "peer reset"));

        private static Task<int> Read(Http2ResponseBodyFixture body, CancellationToken ct = default) =>
            body.Source.ReadAsync(new byte[8], ct).AsTask();

        // Awaiting rethrows what the wait ended with, so an end that is reported as an exception fails here.
        private static async Task AssertEndIsAResultAsync(
            Task<SingleReaderChannel<Http2ResponseBodyChunk>.ReadResult> next) =>
            Assert.IsFalse((await next).TryGetItem(out _), "the end of the body holds no chunk");

        private static async Task EndAsync(Http2ResponseBodyFixture body, BodyEnd end)
        {
            if (end == BodyEnd.Complete)
                body.Source.Complete();
            else if (end == BodyEnd.Fault)
                body.Source.Fault(s_fault);
            else
                await body.Source.DisposeAsync();
        }

        private static async Task AssertOutcomeAsync(Task<int> read, BodyEnd end)
        {
            if (end == BodyEnd.Complete)
                Assert.AreEqual(0, await read);
            else if (end == BodyEnd.Fault)
                Assert.AreSame(s_fault, AssertAsync.ThrowsAsync<UHttpException>(async () => await read));
            else
                AssertAsync.ThrowsAsync<ObjectDisposedException>(async () => await read);
        }

        /// <summary>
        /// Records every exception thrown in the async flow that started it, on any thread: the reader's
        /// continuations carry the flow, other tests and pool work do not. Mono and IL2CPP do not raise the event:
        /// there it records nothing, and <see cref="AssertEndIsAResultAsync"/> is the check (#1912).
        /// </summary>
        private sealed class FirstChanceRecorder : IDisposable
        {
            private static readonly AsyncLocal<FirstChanceRecorder> s_current = new AsyncLocal<FirstChanceRecorder>();

            private readonly ConcurrentQueue<string> _thrown = new ConcurrentQueue<string>();

            internal static FirstChanceRecorder Start()
            {
                var recorder = new FirstChanceRecorder();
                AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
                s_current.Value = recorder;
                try
                {
                    throw new InvalidOperationException("probe");
                }
                catch (InvalidOperationException)
                {
                }

                var raised = recorder._thrown.TryDequeue(out _);
#if NETCOREAPP
                Assert.IsTrue(raised, "FirstChanceException was not raised for the probe");
#else
                if (!raised)
                    TestContext.WriteLine("[#1912] no FirstChanceException on this runtime; only the read result is checked");
#endif
                return recorder;
            }

            internal void AssertNone() =>
                Assert.IsEmpty(_thrown.ToArray(), "exceptions thrown while the body was read to its end");

            public void Dispose()
            {
                s_current.Value = null;
                AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
            }

            private static void OnFirstChance(object sender, FirstChanceExceptionEventArgs e) =>
                s_current.Value?._thrown.Enqueue(e.Exception.GetType().Name + ": " + e.Exception.Message);
        }
    }
}
