using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The one source and timer of a request (#823): the first-byte bound borrows them, and its expiry is never
    /// taken for the request deadline, the caller's cancel or the transport's dispose.
    /// </summary>
    [TestFixture]
    public class RequestDeadlineTests
    {
        // Guard only: never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan NeverFires = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(1);

        [Test]
        public void FirstByteBound_Expires_AndTheRenewedTokenIsLiveUnderTheSameCauses()
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                using var deadline = new RequestDeadline(NeverFires, caller.Token, CancellationToken.None);
                deadline.BeginFirstByteWait(Short);
                await CancelledAsync(deadline.Token);

                Assert.IsTrue(deadline.FirstByteExpired);
                Assert.IsFalse(deadline.IsCancelledByCallerOrTransport);
                Assert.IsFalse(deadline.EndFirstByteWait(), "the connection is closed, whatever the read returned");

                deadline.RenewAfterFirstByteExpiry();
                Assert.IsFalse(deadline.FirstByteExpired);
                Assert.IsFalse(deadline.Token.IsCancellationRequested, "the retry runs under a live token");

                caller.Cancel();
                Assert.IsTrue(deadline.Token.IsCancellationRequested, "the retry observes the caller");
                Assert.IsTrue(deadline.IsCancelledByCallerOrTransport);
            }, Guard);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Renew_AfterACancelThatCameMeanwhile_GivesACancelledToken(bool callerCancels)
        {
            AssertAsync.Run(async () =>
            {
                using var caller = new CancellationTokenSource();
                using var transport = new CancellationTokenSource();
                using var deadline = new RequestDeadline(NeverFires, caller.Token, transport.Token);
                deadline.BeginFirstByteWait(Short);
                await CancelledAsync(deadline.Token);

                (callerCancels ? caller : transport).Cancel();
                deadline.RenewAfterFirstByteExpiry();

                Assert.IsTrue(deadline.Token.IsCancellationRequested);
                Assert.IsTrue(deadline.IsCancelledByCallerOrTransport);
            }, Guard);
        }

        [Test]
        public void RenewedToken_StillFiresForTheRequestDeadline()
        {
            AssertAsync.Run(async () =>
            {
                using var deadline = new RequestDeadline(
                    TimeSpan.FromSeconds(1), CancellationToken.None, CancellationToken.None);
                deadline.BeginFirstByteWait(Short);
                await CancelledAsync(deadline.Token);
                Assert.IsTrue(deadline.FirstByteExpired);

                deadline.RenewAfterFirstByteExpiry();
                await CancelledAsync(deadline.Token);

                Assert.IsFalse(deadline.FirstByteExpired, "this one is the request timeout");
                Assert.IsFalse(deadline.IsCancelledByCallerOrTransport);
            }, Guard);
        }

        [Test]
        public void FirstByteInTime_GivesTheTimerBackToTheRequestDeadline()
        {
            AssertAsync.Run(async () =>
            {
                using var deadline = new RequestDeadline(
                    TimeSpan.FromSeconds(1), CancellationToken.None, CancellationToken.None);
                deadline.BeginFirstByteWait(TimeSpan.FromMilliseconds(900));
                Assert.IsTrue(deadline.EndFirstByteWait());

                await CancelledAsync(deadline.Token);

                Assert.IsFalse(deadline.FirstByteExpired, "this one is the request timeout");
            }, Guard);
        }

        [Test]
        public void RequestDeadlineBeforeTheBound_IsNotAFirstByteExpiry()
        {
            AssertAsync.Run(async () =>
            {
                using var deadline = new RequestDeadline(Short, CancellationToken.None, CancellationToken.None);
                deadline.BeginFirstByteWait(NeverFires);

                await CancelledAsync(deadline.Token);

                Assert.IsFalse(deadline.FirstByteExpired);
                Assert.IsTrue(deadline.EndFirstByteWait());
            }, Guard);
        }

        // The bound's callback can already be queued when the first byte ends the wait. CancelAfter would let it
        // cancel the response that is being read.
        [TestCase(true)]
        [TestCase(false)]
        public void QueuedTimerCallback_AfterTheFirstByte_DoesNotCancel(bool hasRequestTimeout)
        {
            using var deadline = new RequestDeadline(
                hasRequestTimeout ? NeverFires : Timeout.InfiniteTimeSpan, CancellationToken.None, CancellationToken.None);
            deadline.BeginFirstByteWait(TimeSpan.FromMinutes(5));
            Assert.IsTrue(deadline.EndFirstByteWait());

            deadline.OnTimer();

            Assert.IsFalse(deadline.Token.IsCancellationRequested);
            Assert.IsFalse(deadline.FirstByteExpired);
        }

        [Test]
        public void QueuedTimerCallback_AfterDispose_DoesNothing()
        {
            var deadline = new RequestDeadline(NeverFires, CancellationToken.None, CancellationToken.None);
            var token = deadline.Token;
            deadline.Dispose();
            deadline.Dispose();

            Assert.DoesNotThrow(() => deadline.OnTimer());
            Assert.IsFalse(token.IsCancellationRequested);
        }

        private static async Task CancelledAsync(CancellationToken token)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => cancelled.TrySetResult(true)))
                await cancelled.Task;
        }
    }
}
