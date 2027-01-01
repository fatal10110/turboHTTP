using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Pipeline
{
    /// <summary>
    /// #120: one outcome of a <see cref="BufferedResponseCollectorHandler"/> wins, and every response it does not
    /// deliver is disposed and lets go of the request, whichever side comes first.
    /// </summary>
    [TestFixture]
    public class BufferedCollectorOutcomeTests
    {
        [Test]
        public void DeliveredResponse_HoldsTheRequestUntilItIsDisposed()
        {
            using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
            var request = client.Get("https://a-120.example/");
            var collector = Create(request, out var context);
            var owner = new CountingOwner();
            Deliver(collector, owner, context);
            collector.EnsureCompleted();
            request.Dispose();

            Assert.IsTrue(collector.ResponseTask.IsCompletedSuccessfully);
            Assert.IsTrue(request.IsLeaseActive, "the response still holds the request");
            var response = collector.ResponseTask.Result;
            response.Dispose();
            response.Dispose();

            Assert.AreEqual(1, owner.DisposeCalls);
            Assert.IsFalse(request.IsLeaseActive);
        }

        [Test]
        public void ResponseAfterTheOutcome_IsDisposed_AndReleasesTheRequest()
        {
            using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
            var request = client.Get("https://a-120.example/");
            var collector = Create(request, out var context);
            collector.Cancel();
            var owner = new CountingOwner();
            Deliver(collector, owner, context);
            request.Dispose();

            Assert.IsTrue(collector.ResponseTask.IsCanceled);
            Assert.AreEqual(1, owner.DisposeCalls);
            Assert.IsFalse(request.IsLeaseActive);
        }

        [Test]
        public void SecondResponse_IsDisposed_TheFirstIsDelivered()
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://a-120.example/"));
            var collector = Create(request, out var context);
            var first = new CountingOwner();
            var second = new CountingOwner();
            Deliver(collector, first, context);
            Deliver(collector, second, context);
            collector.EnsureCompleted();

            Assert.AreEqual(0, first.DisposeCalls);
            Assert.AreEqual(1, second.DisposeCalls);
            collector.ResponseTask.Result.Dispose();
            Assert.AreEqual(1, first.DisposeCalls);
        }

        [Test]
        public void StageRacingTheFailure_DisposesTheResponseOnce()
        {
            for (var round = 0; round < 200; round++)
            {
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://a-120.example/"));
                var collector = Create(request, out var context);
                var owner = new CountingOwner();
                var failure = new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "late fault"));
                using var start = new Barrier(2);
                var failing = new Thread(() =>
                {
                    start.SignalAndWait();
                    collector.Fail(failure);
                });
                failing.Start();
                start.SignalAndWait();
                Deliver(collector, owner, context);
                failing.Join();
                collector.EnsureCompleted();

                Assert.AreSame(failure, collector.ResponseTask.Exception?.InnerException);
                Assert.AreEqual(1, owner.DisposeCalls);
            }
        }

        private static BufferedResponseCollectorHandler Create(UHttpRequest request, out RequestContext context)
        {
            context = new RequestContext(request);
            return new BufferedResponseCollectorHandler(request, context, CancellationToken.None);
        }

        private static void Deliver(BufferedResponseCollectorHandler collector, IDisposable owner, RequestContext context)
        {
            var body = new DetachedBodySource(new DetachedBufferedBody(new byte[] { 1, 2, 3 }, owner));
            Assert.IsTrue(collector.OnResponseStartAsync(200, new HttpHeaders(), body, context).IsCompletedSuccessfully);
        }

        private sealed class CountingOwner : IDisposable
        {
            private int _disposeCalls;

            public int DisposeCalls => Volatile.Read(ref _disposeCalls);

            public void Dispose() => Interlocked.Increment(ref _disposeCalls);
        }

        /// <summary>A body source that hands its whole body over, so the collector stages the response at once.</summary>
        private sealed class DetachedBodySource : IResponseBodySource
        {
            private readonly DetachedBufferedBody _body;

            public DetachedBodySource(DetachedBufferedBody body)
            {
                _body = body;
            }

            public long? Length => 3;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = _body;
                return true;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => new ValueTask<int>(0);

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) =>
                new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync() => default;
        }
    }
}
