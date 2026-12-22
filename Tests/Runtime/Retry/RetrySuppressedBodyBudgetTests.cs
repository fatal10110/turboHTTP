using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// The body of a suppressed retryable response is discarded within a byte budget, or handed to
    /// the transport's bounded self-drain (issue #514).
    /// </summary>
    public class RetrySuppressedBodyBudgetTests
    {
        private const long LargeBodyBytes = 10L * 1024 * 1024;
        private const long Budget = ResponseBodyDiscardHelper.IntermediateBodyDiscardBudgetBytes;

        [Test]
        public void LargeBodyOfUnknownLength_ReadsAtMostTheBudget_ThenAborts()
        {
            AssertAsync.Run(async () =>
            {
                var body = new CountingBodySource(LargeBodyBytes, declaredLength: null);

                await SuppressAsync(body, selfDrainingTransport: false);

                Assert.That(body.BytesRead, Is.LessThanOrEqualTo(Budget + 1));
                Assert.That(body.BytesRead, Is.GreaterThan(0));
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void BodyDeclaringLengthAboveBudget_IsAbortedWithoutReading()
        {
            AssertAsync.Run(async () =>
            {
                var body = new CountingBodySource(LargeBodyBytes, declaredLength: LargeBodyBytes);

                await SuppressAsync(body, selfDrainingTransport: false);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void BodyEndingExactlyAtBudget_IsReadToItsEnd_AndNotAborted()
        {
            AssertAsync.Run(async () =>
            {
                var body = new CountingBodySource(Budget, declaredLength: null);

                await SuppressAsync(body, selfDrainingTransport: false);

                Assert.AreEqual(Budget, body.BytesRead);
                Assert.AreEqual(0, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void SelfDrainingTransport_BodyIsDisposedWithoutReading()
        {
            AssertAsync.Run(async () =>
            {
                var body = new CountingBodySource(LargeBodyBytes, declaredLength: null);

                await SuppressAsync(body, selfDrainingTransport: true);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(0, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void SelfDrainingTransport_DisposeFailure_AbortsBody()
        {
            AssertAsync.Run(async () =>
            {
                var body = new CountingBodySource(LargeBodyBytes, declaredLength: null) { ThrowOnDispose = true };

                await SuppressAsync(body, selfDrainingTransport: true);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        private static async Task SuppressAsync(IResponseBodySource body, bool selfDrainingTransport)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/suppressed-body"));
            var context = new RequestContext(request);
            if (selfDrainingTransport)
                context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            var detector = new RetryDetectorHandler(
                new NullHandler(),
                CancellationToken.None,
                TimeSpan.FromSeconds(30),
                new RetryPolicy());
            detector.Reset(forwardRequestStart: false);

            await detector.OnResponseStartAsync(
                (int)HttpStatusCode.ServiceUnavailable,
                new HttpHeaders(),
                body,
                context);

            Assert.IsTrue(detector.WasRetryable);
        }

        /// <summary>
        /// A body of <c>totalBytes</c> that counts what is read; <see cref="DrainAsync"/> reads to the
        /// end like the HTTP/1.1 transport's drain.
        /// </summary>
        private sealed class CountingBodySource : IResponseBodySource
        {
            private readonly long _totalBytes;
            private readonly long? _declaredLength;

            internal CountingBodySource(long totalBytes, long? declaredLength)
            {
                _totalBytes = totalBytes;
                _declaredLength = declaredLength;
            }

            public bool ThrowOnDispose { get; set; }

            public long BytesRead { get; private set; }

            public int DrainAsyncCount { get; private set; }

            public int AbortCount { get; private set; }

            public int DisposeAsyncCount { get; private set; }

            public long? Length => _declaredLength;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                Assert.AreEqual(0, AbortCount, "read after abort");
                var read = (int)Math.Min(destination.Length, _totalBytes - BytesRead);
                destination.Span.Slice(0, read).Fill(0x41);
                BytesRead += read;
                return new ValueTask<int>(read);
            }

            public async ValueTask DrainAsync(CancellationToken ct)
            {
                DrainAsyncCount++;
                var buffer = new byte[16 * 1024];
                while (await ReadAsync(buffer, ct).ConfigureAwait(false) > 0)
                {
                }
            }

            public void Abort()
            {
                AbortCount++;
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                return new ValueTask<HttpHeaders>(HttpHeaders.Empty);
            }

            public ValueTask DisposeAsync()
            {
                DisposeAsyncCount++;
                if (ThrowOnDispose)
                    throw new InvalidOperationException("dispose failed");

                return default;
            }
        }

        private sealed class NullHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Assert.Fail("A retryable response must not reach the caller.");
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Assert.Fail($"Unexpected error delivered: {error}");
            }
        }
    }
}
