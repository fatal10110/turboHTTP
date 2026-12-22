using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    /// <summary>
    /// #330: a body that never completes fails its test within the bound instead of blocking the
    /// calling (in PlayMode, the Unity main) thread forever. The NUnit timeout is the backstop
    /// that turns a regression into a failure here too.
    /// </summary>
    [TestFixture]
    public class AssertAsyncBoundTests
    {
        private static readonly TimeSpan ShortBound = TimeSpan.FromMilliseconds(100);

        [Test]
        [Timeout(10000)]
        public void Run_BodyNeverCompletes_FailsWithinTheBound()
        {
            var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var ex = Assert.Throws<AssertAsyncTimeoutException>(
                () => AssertAsync.Run(() => never.Task, ShortBound));

            StringAssert.Contains("did not complete", ex.Message);
            Assert.IsFalse(never.Task.IsCompleted);
        }

        [Test]
        [Timeout(10000)]
        public void ThrowsAsync_BodyNeverCompletes_IsNotMistakenForTheExpectedException()
        {
            var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Even the catch-all ThrowsInstanceOfAsync<Exception> must not accept the bound failure.
            Assert.Throws<AssertAsyncTimeoutException>(
                () => AssertAsync.ThrowsInstanceOfAsync<Exception>(() => never.Task, ShortBound));
        }

        [Test]
        [Timeout(10000)]
        public void Run_BodyCompletesWithinTheBound_PropagatesItsResult()
        {
            AssertAsync.Run(async () => await Task.Yield(), TimeSpan.FromSeconds(5));

            var ex = Assert.Throws<InvalidOperationException>(() => AssertAsync.Run(async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("boom");
            }, TimeSpan.FromSeconds(5)));
            Assert.AreEqual("boom", ex.Message);
        }

        [Test]
        [Timeout(10000)]
        public void Wait_TaskNeverCompletes_FailsWithinTheBound()
        {
            var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Assert.Throws<AssertAsyncTimeoutException>(() => AssertAsync.Wait(never.Task, ShortBound));
        }

        [Test]
        public void RunAndWait_ReturnTheResultOrThrowTheOriginalException()
        {
            Assert.AreEqual(7, AssertAsync.Run(async () =>
            {
                await Task.Yield();
                return 7;
            }));
            Assert.AreEqual("x", AssertAsync.Wait(Task.FromResult("x")));

            var fault = new InvalidOperationException("boom");
            Assert.AreSame(fault, Assert.Throws<InvalidOperationException>(
                () => AssertAsync.Wait(Task.FromException(fault))));
            Assert.AreSame(fault, Assert.Throws<InvalidOperationException>(
                () => AssertAsync.Wait(Task.FromException<int>(fault))));
        }

        [Test]
        public void DefaultBound_IsFiniteAndAboveTheSlowestBoundedBody()
        {
            Assert.Greater(AssertAsync.DefaultBound, TimeSpan.FromSeconds(60));
            Assert.Less(AssertAsync.DefaultBound, TimeSpan.FromMinutes(30));
        }
    }
}
