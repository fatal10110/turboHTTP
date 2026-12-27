#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// A native certificate path verifier (iOS and macOS SecTrust, Android
    /// <c>X509TrustManagerExtensions</c>, Windows crypt32; #239, #248), run by
    /// <see cref="PlatformVerifierRunner"/>.
    /// </summary>
    /// <remarks>
    /// <para>Contract for implementations:</para>
    /// <list type="bullet">
    /// <item>It runs on a dedicated worker thread created for this one verification, never on a pool
    /// or Unity thread, so a JNI bridge may attach and detach it. The thread may run managed TLS
    /// code before and after the call (<see cref="PlatformVerifierThread"/>), none of which uses JNI,
    /// and may hold the lock of that one handshake's engine.</item>
    /// <item><paramref name="chainDer"/> is a private copy of the chain the server sent, leaf
    /// first. <paramref name="host"/> is the target host in platform form (A-label, bare IP
    /// address without brackets).</item>
    /// <item>It returns <see cref="CertificateVerificationStatus.Trusted"/> only with the path the
    /// platform built (DER, leaf first, anchor last). <see cref="CertificateVerificationResult.Detail"/>
    /// never carries certificate contents or platform error text that could.</item>
    /// <item>It never fetches revocation data or anything the server's certificates point to (AIA).
    /// The one download a platform may do is a root of the OS vendor's own root program (#938,
    /// Windows); a call that outlasts <see cref="PlatformVerifierLimits.Timeout"/> is a rejection.</item>
    /// <item>It may throw: any exception is a rejection.</item>
    /// <item>Fail-closed convention (#278): its result starts as a rejection (<c>default</c> is
    /// <see cref="CertificateVerificationStatus.NotVerified"/>), and any native result code it maps
    /// uses 0 for "not set or error", never for success.</item>
    /// </list>
    /// </remarks>
    internal delegate CertificateVerificationResult PlatformCertificateVerifier(
        byte[][] chainDer, string host, DateTime verificationTimeUtc);

    /// <summary>
    /// Bounds for <see cref="PlatformVerifierRunner"/>: how long a native call may take, how many
    /// verifier threads may run at once (in-flight and timed-out calls alike, #922), and how many
    /// timed-out calls may still be running before every new verification is rejected without
    /// starting another thread.
    /// </summary>
    internal sealed class PlatformVerifierLimits
    {
        /// <summary>
        /// Verifier threads that may run at once in production. Larger than the abandoned bound so
        /// a burst of concurrent handshakes waits for a slot instead of failing.
        /// </summary>
        internal const int DefaultMaxRunning = 16;

        /// <summary>
        /// Production bounds: 10 s per call (under <c>TurboTlsClient.DefaultHandshakeTimeoutMillis</c>,
        /// 30 s, which ends the handshake but not a native call in progress, #142), 4 abandoned calls and
        /// <see cref="DefaultMaxRunning"/> running calls.
        /// </summary>
        internal static readonly PlatformVerifierLimits Default =
            new PlatformVerifierLimits(TimeSpan.FromSeconds(10), 4);

        // Never disposed: no AvailableWaitHandle is taken, so it holds no kernel handle, and the
        // production instance lives for the process.
        private readonly SemaphoreSlim _running;
        private int _abandoned;

        internal PlatformVerifierLimits(TimeSpan timeout, int maxAbandoned, int maxRunning = DefaultMaxRunning)
        {
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            if (maxAbandoned < 1)
                throw new ArgumentOutOfRangeException(nameof(maxAbandoned));
            if (maxRunning < 1)
                throw new ArgumentOutOfRangeException(nameof(maxRunning));

            Timeout = timeout;
            MaxAbandoned = maxAbandoned;
            MaxRunning = maxRunning;
            _running = new SemaphoreSlim(maxRunning, maxRunning);
        }

        /// <summary>
        /// Longest a native call may run before the chain is rejected, and longest a verification
        /// waits for a free thread slot (<see cref="MaxRunning"/>). For a handshake the first bound
        /// covers the whole step on the verifier thread (<see cref="PlatformVerifierThread"/>).
        /// </summary>
        internal TimeSpan Timeout { get; }

        /// <summary>Timed-out calls still running at which new verifications fail fast.</summary>
        internal int MaxAbandoned { get; }

        /// <summary>
        /// Verifier threads that may exist at once: a slot is taken before the thread starts and
        /// released when the native call returns, so timed-out calls keep theirs until then.
        /// </summary>
        internal int MaxRunning { get; }

        /// <summary>Verifier threads that hold a slot (in flight or abandoned, not yet returned).</summary>
        internal int Running => MaxRunning - _running.CurrentCount;

        /// <summary>Timed-out calls that have not returned yet.</summary>
        internal int Abandoned => Volatile.Read(ref _abandoned);

        internal void AddAbandoned() => Interlocked.Increment(ref _abandoned);

        internal void ReleaseAbandoned() => Interlocked.Decrement(ref _abandoned);

        /// <summary>
        /// Takes a running slot, blocking up to <see cref="Timeout"/> for one to free. Only for
        /// synchronous callers; a handshake uses <see cref="TryEnterRunningAsync"/> (#923).
        /// </summary>
        internal bool TryEnterRunning() => _running.Wait(Timeout);

        /// <summary><see cref="TryEnterRunning"/> without blocking a thread during the wait.</summary>
        internal Task<bool> TryEnterRunningAsync() => _running.WaitAsync(Timeout);

        /// <summary>
        /// Returns a slot taken by <see cref="TryEnterRunning"/> or <see cref="TryEnterRunningAsync"/>;
        /// exactly once per slot.
        /// </summary>
        internal void ExitRunning() => _running.Release();
    }

    /// <summary>
    /// Runs a <see cref="PlatformCertificateVerifier"/> with fail-closed handling: a bridge that
    /// throws, times out, returns an unknown status or a path that is empty, oversized, malformed
    /// or does not start at the server's leaf is a rejection, never <c>Trusted</c>.
    /// </summary>
    /// <remarks>
    /// <para>Handshakes reach it on a verifier thread already (<see cref="PlatformVerifierThread"/>,
    /// #923): the verifier runs inline there, and that class owns the slot, the timeout and the
    /// abandoned count.</para>
    /// <para>On any other thread the call is synchronous and blocks its caller, a pool worker
    /// included, for up to twice <see cref="PlatformVerifierLimits.Timeout"/>: the wait for a free
    /// slot, then <see cref="Thread.Join(TimeSpan)"/> on the worker it starts. The number of callers
    /// blocked this way is not bounded, so no handshake may take this path. A worker that outlives the
    /// timeout is abandoned (its result is dropped) and counted in
    /// <see cref="PlatformVerifierLimits.Abandoned"/> until it returns.</para>
    /// <para>Every worker, abandoned or not, holds one of
    /// <see cref="PlatformVerifierLimits.MaxRunning"/> slots from before its thread starts until the
    /// native call returns (#922), so the verifier thread count is bounded by that limit; a
    /// verification that finds no free slot within the timeout is rejected.</para>
    /// </remarks>
    internal static class PlatformVerifierRunner
    {
        /// <summary>
        /// Longest built path accepted from a platform: the longest chain a server may send plus
        /// the anchor the platform appends.
        /// </summary>
        internal const int MaxPathLength = ServerCertificateVerifier.MaxChainLength + 1;

        internal const string ThreadName = "TurboHTTP certificate verifier";
        internal const string UnresponsiveDetail = "platform verifier unresponsive";
        internal const string BusyDetail = "platform verifier busy";
        internal const string TimedOutDetail = "platform verifier timed out";
        internal const string StartFailedDetail = "platform verifier could not start: ";
        internal const string FailedDetail = "platform verifier failed: ";

        internal static CertificateVerificationResult Run(
            PlatformCertificateVerifier verifier, IReadOnlyList<byte[]> chainDer, string host,
            DateTime verificationTimeUtc, PlatformVerifierLimits limits)
        {
            if (verifier == null)
            {
                return Fail(CertificateVerificationStatus.NoVerifier, ServerCertificateVerifier.NoVerifierDetail);
            }

            if (string.IsNullOrEmpty(host))
                return Fail(CertificateVerificationStatus.Invalid, "no target host for the platform verifier");

            var step = PlatformVerifierThread.Current;
            if (step == null && limits.Abandoned >= limits.MaxAbandoned)
                return Fail(CertificateVerificationStatus.Invalid, UnresponsiveDetail);

            var copy = new byte[chainDer.Count][];
            for (int i = 0; i < copy.Length; i++)
            {
                var der = chainDer[i];
                if (der == null || der.Length == 0)
                    return Fail(CertificateVerificationStatus.Invalid, "malformed certificate in chain");
                copy[i] = (byte[])der.Clone();
            }

            // #923: this thread is the verifier thread; its step holds the slot and the timeout.
            if (step != null)
                return CheckResult(step.Verify(verifier, copy, host, verificationTimeUtc), chainDer[0]);

            // #922: the thread bound counts every call whose thread exists, not only timed-out ones,
            // so concurrent handshakes cannot start verifier threads without limit.
            if (!limits.TryEnterRunning())
                return Fail(CertificateVerificationStatus.Invalid, BusyDetail);

            // From here the slot belongs to the worker (Execute's finally returns it) once Start
            // succeeds; until then this method returns it.
            bool started = false;
            try
            {
                var call = new Call(verifier, copy, host, verificationTimeUtc, limits);
                var worker = new Thread(call.Execute) { IsBackground = true, Name = ThreadName };
                try
                {
                    worker.Start();
                    started = true;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    return Fail(CertificateVerificationStatus.Invalid,
                        StartFailedDetail + ex.GetType().Name);
                }

                return Await(call, worker, chainDer[0], limits);
            }
            finally
            {
                if (!started)
                    limits.ExitRunning();
            }
        }

        private static CertificateVerificationResult Await(
            Call call, Thread worker, byte[] serverLeaf, PlatformVerifierLimits limits)
        {
            // Join is a full synchronization point, so the worker's Result/Error writes are
            // visible. If the worker finishes between a timed-out Join and TryAbandon, the CAS
            // in TryAbandon fails and its Interlocked write in Execute orders the result.
            if (!worker.Join(limits.Timeout) && call.TryAbandon())
            {
                limits.AddAbandoned();
                return Fail(CertificateVerificationStatus.Invalid, TimedOutDetail);
            }

            if (call.Error != null)
            {
                return Fail(CertificateVerificationStatus.Invalid,
                    FailedDetail + call.Error.GetType().Name);
            }

            return CheckResult(call.Result, serverLeaf);
        }

        /// <summary>
        /// Accepts a bridge's <c>Trusted</c> only with a well-formed path that starts at the leaf
        /// the server sent (the one host-name and leaf checks ran on); passes rejections through
        /// without a path.
        /// </summary>
        internal static CertificateVerificationResult CheckResult(
            CertificateVerificationResult result, byte[] serverLeaf)
        {
            switch (result.Status)
            {
                case CertificateVerificationStatus.Trusted:
                    break;
                case CertificateVerificationStatus.NotVerified:
                    // default(CertificateVerificationResult), or a bridge that never set its result.
                    return Fail(CertificateVerificationStatus.Invalid, "platform verifier returned no result");
                case CertificateVerificationStatus.UntrustedRoot:
                case CertificateVerificationStatus.NotTimeValid:
                case CertificateVerificationStatus.Invalid:
                case CertificateVerificationStatus.NoVerifier:
                    return Fail(result.Status, result.Detail ?? "rejected by the platform verifier");
                default:
                    return Fail(CertificateVerificationStatus.Invalid, "platform verifier returned an unknown status");
            }

            var path = result.Path;
            if (path == null || path.Length == 0)
                return Fail(CertificateVerificationStatus.Invalid, "platform verifier returned no path");

            if (path.Length > MaxPathLength)
            {
                return Fail(CertificateVerificationStatus.Invalid,
                    $"platform path longer than {MaxPathLength}");
            }

            foreach (var der in path)
            {
                // A DER certificate is a SEQUENCE; full parsing happens in the provider
                // (CheckPathSignatureAlgorithms), which rejects anything else.
                if (der == null || der.Length < 2 || der[0] != 0x30)
                    return Fail(CertificateVerificationStatus.Invalid, "malformed certificate in the platform path");
            }

            if (!ServerCertificateVerifier.SameBytes(path[0], serverLeaf))
            {
                return Fail(CertificateVerificationStatus.Invalid,
                    "platform path does not start at the server certificate");
            }

            return CertificateVerificationResult.Trusted(path);
        }

        private static CertificateVerificationResult Fail(CertificateVerificationStatus status, string detail)
            => CertificateVerificationResult.Rejected(status, detail);

        private sealed class Call
        {
            private const int Running = 0;
            private const int Completed = 1;
            private const int Abandoned = 2;

            private readonly PlatformCertificateVerifier _verifier;
            private readonly byte[][] _chainDer;
            private readonly string _host;
            private readonly DateTime _verificationTimeUtc;
            private readonly PlatformVerifierLimits _limits;
            private int _state;

            internal Call(PlatformCertificateVerifier verifier, byte[][] chainDer, string host,
                DateTime verificationTimeUtc, PlatformVerifierLimits limits)
            {
                _verifier = verifier;
                _chainDer = chainDer;
                _host = host;
                _verificationTimeUtc = verificationTimeUtc;
                _limits = limits;
            }

            internal CertificateVerificationResult Result { get; private set; }

            internal Exception Error { get; private set; }

            internal void Execute()
            {
                try
                {
                    Result = _verifier(_chainDer, _host, _verificationTimeUtc);
                }
                catch (Exception ex)
                {
                    // Everything: an exception escaping a worker thread terminates the process.
                    Error = ex;
                }
                finally
                {
                    if (Interlocked.CompareExchange(ref _state, Completed, Running) == Abandoned)
                        _limits.ReleaseAbandoned();
                    _limits.ExitRunning();
                }
            }

            /// <summary>True when the worker had not finished; its result will be dropped.</summary>
            internal bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Running) == Running;
        }
    }
}
