#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// A synchronous step of a TLS handshake that may call a <see cref="PlatformCertificateVerifier"/>
    /// (through <see cref="ServerCertificateVerifier"/>), for <see cref="PlatformVerifierThread"/>.
    /// </summary>
    internal interface IPlatformVerifierStep
    {
        /// <summary>
        /// Runs the step. Its exceptions propagate unchanged from
        /// <see cref="PlatformVerifierThread.RunAsync"/>.
        /// </summary>
        void Execute();

        /// <summary>
        /// Called once, on the step's thread, when <see cref="Execute"/> ends after the step was
        /// abandoned: gives back what the step used, because its caller is long gone.
        /// </summary>
        void OnAbandonedStepEnded();
    }

    /// <summary>How a step run by <see cref="PlatformVerifierThread.RunAsync"/> ended.</summary>
    internal enum PlatformVerifierStepOutcome
    {
        /// <summary>The step ended without reaching a certificate verification.</summary>
        NotReached = 0,

        /// <summary>The step ran a verification and did not throw.</summary>
        Reached = 1,

        /// <summary>
        /// The step did not end within <see cref="PlatformVerifierLimits.Timeout"/>. Its thread still
        /// runs and owns everything the step uses until
        /// <see cref="IPlatformVerifierStep.OnAbandonedStepEnded"/>. The certificate is rejected.
        /// </summary>
        Abandoned = 2,
    }

    /// <summary>
    /// Runs the part of a TLS handshake that may verify the server certificate on the dedicated
    /// verifier thread, so that no pool thread is blocked while the platform verifier runs (#923).
    /// </summary>
    /// <remarks>
    /// <para>The TLS engine needs the verdict synchronously, inside its input processing. The whole
    /// step therefore runs on a new background thread and <see cref="PlatformVerifierRunner.Run"/>
    /// calls the verifier inline there; the handshake awaits the step. The wait for one of the
    /// <see cref="PlatformVerifierLimits.MaxRunning"/> slots is asynchronous too, and precedes the
    /// thread.</para>
    /// <para>Every failure to get a verdict is a rejection. With no free slot in time, too many
    /// abandoned calls or a thread that does not start, the step runs on the calling thread and a
    /// verification it reaches is rejected at once without calling the verifier, so the engine still
    /// reports its alert. A step that outlives <see cref="PlatformVerifierLimits.Timeout"/> is
    /// abandoned: it is counted in <see cref="PlatformVerifierLimits.Abandoned"/> and keeps its slot
    /// until it ends, and the caller must fail the handshake without touching what the step uses.</para>
    /// <para>Cost: one thread start per step, and at most
    /// <see cref="PlatformVerifierLimits.MaxRunning"/> such threads at once.</para>
    /// </remarks>
    internal static class PlatformVerifierThread
    {
        // The step the current thread runs; null on every other thread.
        [ThreadStatic]
        private static Step t_current;

        /// <summary>The step the calling thread runs, or null.</summary>
        internal static Step Current => t_current;

        /// <summary>
        /// Runs <paramref name="step"/> on a verifier thread, never blocking the caller. The returned
        /// task resumes on the thread pool, not on that thread.
        /// </summary>
        internal static async Task<PlatformVerifierStepOutcome> RunAsync(
            IPlatformVerifierStep step, PlatformVerifierLimits limits)
        {
            if (limits.Abandoned >= limits.MaxAbandoned)
                return RunRejecting(step, limits, PlatformVerifierRunner.UnresponsiveDetail);

            if (!await limits.TryEnterRunningAsync().ConfigureAwait(false))
                return RunRejecting(step, limits, PlatformVerifierRunner.BusyDetail);

            // From here the slot belongs to the thread (Step.Run's finally returns it) once Start
            // succeeds; until then this method returns it.
            Step running = null;
            string startFailure = null;
            bool started = false;
            try
            {
                running = new Step(step, limits, rejection: null);
                new Thread(running.Run) { IsBackground = true, Name = PlatformVerifierRunner.ThreadName }.Start();
                started = true;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                startFailure = PlatformVerifierRunner.StartFailedDetail + ex.GetType().Name;
            }
            finally
            {
                if (!started)
                    limits.ExitRunning();
            }

            return started
                ? await WaitAsync(running, limits).ConfigureAwait(false)
                : RunRejecting(step, limits, startFailure);
        }

        private static async Task<PlatformVerifierStepOutcome> WaitAsync(Step running, PlatformVerifierLimits limits)
        {
            using (var ended = new CancellationTokenSource())
            {
                Task timeout = Task.Delay(limits.Timeout, ended.Token);
                Task first = await Task.WhenAny(running.Completion, timeout).ConfigureAwait(false);

                // When the step ends between the timeout and TryAbandon, the CAS fails and its
                // completion follows at once.
                if (first == timeout && running.TryAbandon())
                {
                    limits.AddAbandoned();
                    return PlatformVerifierStepOutcome.Abandoned;
                }

                ended.Cancel();
            }

            return await running.Completion.ConfigureAwait(false);
        }

        /// <summary>Runs the step on the calling thread; a verification it reaches is rejected at once.</summary>
        private static PlatformVerifierStepOutcome RunRejecting(
            IPlatformVerifierStep work, PlatformVerifierLimits limits, string rejection)
        {
            var step = new Step(work, limits, rejection);
            var previous = t_current;
            t_current = step;
            try
            {
                work.Execute();
            }
            finally
            {
                t_current = previous;
            }

            return step.Outcome;
        }

        /// <summary>One step in progress.</summary>
        internal sealed class Step
        {
            private const int Running = 0;
            private const int Completed = 1;
            private const int Abandoned = 2;

            private readonly IPlatformVerifierStep _work;
            private readonly PlatformVerifierLimits _limits;
            private readonly string _rejection;
            // Asynchronous continuations: the handshake must not go on, on this thread.
            private readonly TaskCompletionSource<PlatformVerifierStepOutcome> _completion =
                new TaskCompletionSource<PlatformVerifierStepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            private bool _reached; // step thread only
            private int _state;

            internal Step(IPlatformVerifierStep work, PlatformVerifierLimits limits, string rejection)
            {
                _work = work;
                _limits = limits;
                _rejection = rejection;
            }

            /// <summary>Ends when the step does; never when it was abandoned.</summary>
            internal Task<PlatformVerifierStepOutcome> Completion => _completion.Task;

            internal PlatformVerifierStepOutcome Outcome
                => _reached ? PlatformVerifierStepOutcome.Reached : PlatformVerifierStepOutcome.NotReached;

            /// <summary>True when the step had not ended; its outcome will be dropped.</summary>
            internal bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Running) == Running;

            /// <summary>The body of the step's thread.</summary>
            internal void Run()
            {
                Exception error = null;
                bool abandoned = false;
                try
                {
                    t_current = this;
                    _work.Execute();
                }
                catch (Exception ex)
                {
                    // Everything: an exception escaping a worker thread terminates the process.
                    error = ex;
                }
                finally
                {
                    t_current = null;
                    abandoned = Interlocked.CompareExchange(ref _state, Completed, Running) == Abandoned;
                    if (abandoned)
                        _limits.ReleaseAbandoned();
                    _limits.ExitRunning();
                }

                if (abandoned)
                {
                    try
                    {
                        _work.OnAbandonedStepEnded();
                    }
                    catch
                    {
                        // The end of a worker thread: an escaping exception terminates the process, and the
                        // handshake that would report it failed when the step was abandoned.
                    }
                }
                else if (error != null)
                {
                    _completion.TrySetException(error);
                }
                else
                {
                    _completion.TrySetResult(Outcome);
                }
            }

            /// <summary>
            /// Calls the verifier inline on the step's thread; its exceptions are rejections. Once the
            /// step was abandoned a late verdict is dropped, whatever it is.
            /// </summary>
            internal CertificateVerificationResult Verify(
                PlatformCertificateVerifier verifier, byte[][] chainDer, string host, DateTime verificationTimeUtc)
            {
                _reached = true;
                if (_rejection != null)
                    return CertificateVerificationResult.Rejected(CertificateVerificationStatus.Invalid, _rejection);

                CertificateVerificationResult result;
                try
                {
                    result = verifier(chainDer, host, verificationTimeUtc);
                }
                catch (Exception ex)
                {
                    return CertificateVerificationResult.Rejected(CertificateVerificationStatus.Invalid,
                        PlatformVerifierRunner.FailedDetail + ex.GetType().Name);
                }

                return Volatile.Read(ref _state) == Abandoned
                    ? CertificateVerificationResult.Rejected(
                        CertificateVerificationStatus.Invalid, PlatformVerifierRunner.TimedOutDetail)
                    : result;
            }
        }
    }
}
