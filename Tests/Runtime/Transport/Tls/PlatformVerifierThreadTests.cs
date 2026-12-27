using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #923: <see cref="PlatformVerifierThread"/> runs a handshake step with its verification on one
    /// dedicated thread, never blocks its caller, and gives the slot back exactly once.
    /// </summary>
    [TestFixture]
    public class PlatformVerifierThreadTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
        private static readonly byte[] Leaf = { 0x30, 0x03, 0x02, 0x01, 0x01 };

        private static readonly PlatformCertificateVerifier Trusting = (chain, host, time) =>
            new CertificateVerificationResult(CertificateVerificationStatus.Trusted, null, new[] { Leaf });

        private ManualResetEventSlim _release;

        [SetUp]
        public void SetUp() => _release = new ManualResetEventSlim(false);

        [TearDown]
        public void TearDown() => _release.Set();

        [Test]
        public void Verifier_RunsInlineOnTheStepThread_WhichIsNotAPoolThread()
        {
            AssertAsync.Run(async () =>
            {
                var limits = new PlatformVerifierLimits(Bound, maxAbandoned: 1, maxRunning: 1);
                int stepThread = 0, verifierThread = 0;
                bool pool = true;
                var step = new TestStep(() => stepThread = Environment.CurrentManagedThreadId, (chain, host, time) =>
                {
                    verifierThread = Environment.CurrentManagedThreadId;
                    pool = Thread.CurrentThread.IsThreadPoolThread;
                    return Trusting(chain, host, time);
                }, limits);

                Assert.AreEqual(PlatformVerifierStepOutcome.Reached, await PlatformVerifierThread.RunAsync(step, limits));
                Assert.AreEqual(CertificateVerificationStatus.Trusted, step.Result.Status, step.Result.Detail);
                Assert.AreEqual(stepThread, verifierThread, "The verification must not start a second thread.");
                Assert.IsFalse(pool, "A JNI bridge attaches and detaches this thread, so it must not be shared.");
                Assert.IsNull(PlatformVerifierThread.Current);
                Assert.AreEqual(0, limits.Running);
                Assert.AreEqual(0, step.AbandonedEnds);
            });
        }

        [Test]
        public void StepWithoutVerification_ReportsNotReached_AndItsExceptionIsUnchanged()
        {
            AssertAsync.Run(async () =>
            {
                var limits = new PlatformVerifierLimits(Bound, maxAbandoned: 1, maxRunning: 1);
                Assert.AreEqual(PlatformVerifierStepOutcome.NotReached,
                    await PlatformVerifierThread.RunAsync(new TestStep(null, null, limits), limits));

                var marker = new InvalidOperationException("marker");
                Exception thrown = null;
                try
                {
                    await PlatformVerifierThread.RunAsync(new TestStep(() => throw marker, null, limits), limits);
                }
                catch (InvalidOperationException ex)
                {
                    thrown = ex;
                }

                Assert.AreSame(marker, thrown);
                Assert.AreEqual(0, limits.Running, "A step that throws gives its slot back.");
            });
        }

        [Test]
        public void VerifierThatThrows_IsARejection_AndGivesItsSlotBack()
        {
            AssertAsync.Run(async () =>
            {
                var limits = new PlatformVerifierLimits(Bound, maxAbandoned: 1, maxRunning: 1);
                var step = new TestStep(null, (chain, host, time) => throw new InvalidOperationException("secret"), limits);

                Assert.AreEqual(PlatformVerifierStepOutcome.Reached, await Bounded(PlatformVerifierThread.RunAsync(step, limits)));
                Assert.AreEqual(CertificateVerificationStatus.Invalid, step.Result.Status);
                Assert.AreEqual("platform verifier failed: InvalidOperationException", step.Result.Detail,
                    "The type only: a platform message could carry certificate contents.");
                Assert.AreEqual(0, limits.Running);
                Assert.AreEqual(0, limits.Abandoned);
            });
        }

        [Test]
        public void NoFreeSlot_WaitsWithoutBlockingTheCaller_ThenRunsOrRejects()
        {
            AssertAsync.Run(async () =>
            {
                // The wait cannot end by itself within the test.
                var patient = new PlatformVerifierLimits(TimeSpan.FromMinutes(10), maxAbandoned: 1, maxRunning: 1);
                Assert.IsTrue(patient.TryEnterRunning());
                var step = new TestStep(null, Trusting, patient);
                // A blocking wait would never reach the next line.
                var waiting = PlatformVerifierThread.RunAsync(step, patient);
                Assert.IsFalse(waiting.IsCompleted);
                patient.ExitRunning();
                Assert.AreEqual(PlatformVerifierStepOutcome.Reached, await Bounded(waiting));
                Assert.AreEqual(CertificateVerificationStatus.Trusted, step.Result.Status, step.Result.Detail);
                Assert.AreEqual(0, patient.Running);

                var impatient = new PlatformVerifierLimits(TimeSpan.FromMilliseconds(50), maxAbandoned: 1, maxRunning: 1);
                Assert.IsTrue(impatient.TryEnterRunning());
                int calls = 0;
                var rejected = new TestStep(null, Counting(() => calls++), impatient);
                await Bounded(PlatformVerifierThread.RunAsync(rejected, impatient));
                Assert.AreEqual(CertificateVerificationStatus.Invalid, rejected.Result.Status);
                StringAssert.Contains("busy", rejected.Result.Detail);
                Assert.AreEqual(0, calls, "A verification without a slot must not reach the verifier.");
                Assert.AreEqual(1, impatient.Running, "Only the slot this test took is held.");
            });
        }

        [Test]
        public void VerifierThatNeverReturns_IsAbandoned_KeepsItsSlot_AndItsLateTrustIsDropped()
        {
            var release = _release;
            AssertAsync.Run(async () =>
            {
                var limits = new PlatformVerifierLimits(TimeSpan.FromMilliseconds(200), maxAbandoned: 1, maxRunning: 2);
                var step = new TestStep(null, (chain, host, time) =>
                {
                    release.Wait();
                    return Trusting(chain, host, time);
                }, limits);

                Assert.AreEqual(PlatformVerifierStepOutcome.Abandoned, await Bounded(PlatformVerifierThread.RunAsync(step, limits)));
                Assert.AreEqual(1, limits.Abandoned);
                Assert.AreEqual(1, limits.Running, "An abandoned step keeps its slot.");
                Assert.AreEqual(0, step.AbandonedEnds, "The step still owns what it uses.");

                // At MaxAbandoned the next verification fails without a thread or a verifier call.
                int calls = 0;
                var next = new TestStep(null, Counting(() => calls++), limits);
                await Bounded(PlatformVerifierThread.RunAsync(next, limits));
                StringAssert.Contains("unresponsive", next.Result.Detail);
                Assert.AreEqual(0, calls);
                Assert.AreEqual(1, limits.Running);

                release.Set();
                await Bounded(step.AbandonedEnded);
                Assert.AreEqual(CertificateVerificationStatus.Invalid, step.Result.Status, "A late verdict is never Trusted.");
                StringAssert.Contains("timed out", step.Result.Detail);
                Assert.AreEqual(1, step.AbandonedEnds);
                Assert.AreEqual(0, limits.Abandoned);
                Assert.AreEqual(0, limits.Running);
            });
        }

        private static PlatformCertificateVerifier Counting(Action count) => (chain, host, time) =>
        {
            count();
            return Trusting(chain, host, time);
        };

        private static async Task<PlatformVerifierStepOutcome> Bounded(Task<PlatformVerifierStepOutcome> task)
        {
            await Bounded((Task)task);
            return await task;
        }

        private static async Task Bounded(Task task)
        {
            Assert.AreSame(task, await Task.WhenAny(task, Task.Delay(Bound)), "The step did not end in time.");
            await task;
        }

        private sealed class TestStep : IPlatformVerifierStep
        {
            private readonly Action _before;
            private readonly PlatformCertificateVerifier _verifier;
            private readonly PlatformVerifierLimits _limits;
            private readonly TaskCompletionSource<bool> _abandonedEnded =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _abandonedEnds;

            internal TestStep(Action before, PlatformCertificateVerifier verifier, PlatformVerifierLimits limits)
            {
                _before = before;
                _verifier = verifier;
                _limits = limits;
            }

            internal CertificateVerificationResult Result { get; private set; }

            internal int AbandonedEnds => Volatile.Read(ref _abandonedEnds);

            internal Task AbandonedEnded => _abandonedEnded.Task;

            public void Execute()
            {
                _before?.Invoke();
                if (_verifier != null)
                    Result = PlatformVerifierRunner.Run(_verifier, new[] { Leaf }, "example.com", DateTime.UtcNow, _limits);
            }

            public void OnAbandonedStepEnded()
            {
                Interlocked.Increment(ref _abandonedEnds);
                _abandonedEnded.TrySetResult(true);
            }
        }
    }
}
