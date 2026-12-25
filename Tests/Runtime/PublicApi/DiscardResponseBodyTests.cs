using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary>
    /// <see cref="RequestContext.DiscardResponseBodyAsync"/> (#76): the contexts here carry no transport flag, so
    /// the body is read within the documented bounds.
    /// </summary>
    [TestFixture]
    public class DiscardResponseBodyTests
    {
        private const int DiscardLimitBytes = 64 * 1024;
        private static readonly TimeSpan LongTimeout = TimeSpan.FromMinutes(1);

        [Test]
        public void SmallBody_IsReadToItsEndAndDisposed()
        {
            var body = new ProbeResponseBody(DiscardLimitBytes);

            Discard(body, LongTimeout);

            Assert.AreEqual(DiscardLimitBytes, body.BytesRead);
            Assert.AreEqual(0, body.AbortCount);
            Assert.AreEqual(1, body.DisposeCount);
        }

        [Test]
        public void EndlessBody_IsAbortedAtTheLimit()
        {
            var body = new ProbeResponseBody(long.MaxValue);

            Discard(body, LongTimeout);

            Assert.That(body.BytesRead, Is.InRange(DiscardLimitBytes, DiscardLimitBytes + 1));
            Assert.That(body.AbortCount, Is.GreaterThan(0));
            Assert.AreEqual(1, body.DisposeCount);
        }

        [Test]
        public void BodyDeclaringMoreThanTheLimit_IsAbortedUnread()
        {
            var body = new ProbeResponseBody(DiscardLimitBytes + 1, declaredLength: DiscardLimitBytes + 1);

            Discard(body, LongTimeout);

            Assert.AreEqual(0, body.BytesRead);
            Assert.That(body.AbortCount, Is.GreaterThan(0));
            Assert.AreEqual(1, body.DisposeCount);
        }

        [Test]
        public void SlowBody_IsAbortedAtTheTimeout_WithoutAnError()
        {
            var body = new StalledBody();

            Discard(body, TimeSpan.FromMilliseconds(1));

            Assert.That(body.AbortCount, Is.GreaterThan(0));
            Assert.AreEqual(1, body.DisposeCount);
        }

        [Test]
        public void CancellationWhileReading_AbortsTheBodyAndThrows([Values] bool abortThrows)
        {
            using var cts = new CancellationTokenSource();
            var body = new StalledBody(abortThrows);

            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () =>
            {
                var discard = CreateContext().DiscardResponseBodyAsync(body, LongTimeout, cts.Token).AsTask();
                await body.ReadStarted;
                Assert.IsFalse(discard.IsCompleted);
                cts.Cancel();
                await discard;
            });

            Assert.That(body.AbortCount, Is.GreaterThan(0));
            Assert.AreEqual(1, body.DisposeCount);
        }

        /// <summary>The failure of a body nobody will see is not the caller's, not even one of its abort.</summary>
        [Test]
        public void FailureOfTheBody_IsSwallowed([Values] bool abortThrows, [Values] bool disposeThrows)
        {
            var body = new FailingBody(abortThrows, disposeThrows);

            Discard(body, LongTimeout);

            Assert.That(body.AbortCount, Is.GreaterThan(0));
            Assert.AreEqual(1, body.DisposeCount);
        }

        // Ticks in [TestCase], not a TestCaseSource method: managed stripping at High removes a source method
        // of this assembly that only nameof names (#1906).
        [TestCase(0L)]
        [TestCase(-TimeSpan.TicksPerMillisecond)] // Timeout.InfiniteTimeSpan
        [TestCase((int.MaxValue + 1L) * TimeSpan.TicksPerMillisecond)]
        [TestCase(long.MaxValue)] // TimeSpan.MaxValue
        public void TimeoutOutOfRange_ThrowsBeforeTheBodyIsTouched(long timeoutTicks)
        {
            var timeout = TimeSpan.FromTicks(timeoutTicks);
            var body = new ProbeResponseBody(10);

            var error = AssertAsync.ThrowsAsync<ArgumentOutOfRangeException>(
                () => CreateContext().DiscardResponseBodyAsync(body, timeout, CancellationToken.None).AsTask());

            Assert.AreEqual("timeout", error.ParamName);
            Assert.IsFalse(body.WasTouched);
        }

        [Test]
        public void LongestTimeout_IsAccepted()
        {
            var body = new ProbeResponseBody(10);

            Discard(body, TimeSpan.FromMilliseconds(int.MaxValue));

            Assert.AreEqual(10, body.BytesRead);
            Assert.AreEqual(1, body.DisposeCount);
        }

        [Test]
        public void NullBody_IsANoOp()
        {
            Discard(null, LongTimeout);
        }

        private static void Discard(IResponseBodySource body, TimeSpan timeout)
        {
            AssertAsync.Run(
                () => CreateContext().DiscardResponseBodyAsync(body, timeout, CancellationToken.None).AsTask());
        }

        private static RequestContext CreateContext() =>
            new RequestContext(new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url)));

        /// <summary>A body whose read ends only when its token fires.</summary>
        private sealed class StalledBody : ProbeResponseBody
        {
            private readonly TaskCompletionSource<bool> _readStarted = Gate.Create();
            private readonly bool _abortThrows;

            internal StalledBody(bool abortThrows = false) => _abortThrows = abortThrows;

            internal Task ReadStarted => _readStarted.Task;

            public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                var cancelled = Gate.Create();
                using (ct.Register(() => cancelled.TrySetCanceled(ct)))
                {
                    _readStarted.TrySetResult(true);
                    await cancelled.Task.ConfigureAwait(false);
                    return 0;
                }
            }

            public override void Abort()
            {
                base.Abort();
                if (_abortThrows)
                    throw new IOException("abort failed");
            }
        }

        private sealed class FailingBody : ProbeResponseBody
        {
            private readonly bool _abortThrows;
            private readonly bool _disposeThrows;

            internal FailingBody(bool abortThrows, bool disposeThrows)
            {
                _abortThrows = abortThrows;
                _disposeThrows = disposeThrows;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) =>
                throw new IOException("read failed");

            public override void Abort()
            {
                base.Abort();
                if (_abortThrows)
                    throw new IOException("abort failed");
            }

            public override async ValueTask DisposeAsync()
            {
                await base.DisposeAsync();
                if (_disposeThrows)
                    throw new IOException("dispose failed");
            }
        }
    }
}
