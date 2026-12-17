#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;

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
    /// <item>It runs on a dedicated worker thread created for this one call, which exits right
    /// after it returns (a JNI bridge may attach and detach it).</item>
    /// <item><paramref name="chainDer"/> is a private copy of the chain the server sent, leaf
    /// first. <paramref name="host"/> is the target host in platform form (A-label, bare IP
    /// address without brackets).</item>
    /// <item>It returns <see cref="CertificateVerificationStatus.Trusted"/> only with the path the
    /// platform built (DER, leaf first, anchor last). <see cref="CertificateVerificationResult.Detail"/>
    /// never carries certificate contents or platform error text that could.</item>
    /// <item>It never fetches from the network. It may throw: any exception is a rejection.</item>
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
        /// 30 s, which cannot interrupt a synchronous call, #142), 4 abandoned calls and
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
        /// waits for a free thread slot (<see cref="MaxRunning"/>).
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
        /// Takes a running slot, waiting up to <see cref="Timeout"/> for one to free. The caller
        /// already blocks synchronously (the handshake thread inside BouncyCastle, #142).
        /// </summary>
        internal bool TryEnterRunning() => _running.Wait(Timeout);

        /// <summary>Returns a slot taken by <see cref="TryEnterRunning"/>; exactly once per slot.</summary>
        internal void ExitRunning() => _running.Release();
    }

    /// <summary>
    /// Runs a <see cref="PlatformCertificateVerifier"/> with fail-closed handling: a bridge that
    /// throws, times out, returns an unknown status or a path that is empty, oversized, malformed
    /// or does not start at the server's leaf is a rejection, never <c>Trusted</c>.
    /// </summary>
    /// <remarks>
    /// The handshake thread waits for the worker with <see cref="Thread.Join(TimeSpan)"/>; it is
    /// already synchronous inside BouncyCastle's input processing (#142), so no async work is
    /// blocked on. A worker that outlives the timeout is abandoned (its result is dropped) and
    /// counted in <see cref="PlatformVerifierLimits.Abandoned"/> until it returns. Every worker,
    /// abandoned or not, holds one of <see cref="PlatformVerifierLimits.MaxRunning"/> slots from
    /// before its thread starts until the native call returns (#922), so the verifier thread count
    /// is bounded by that limit; a verification that finds no free slot within the timeout is
    /// rejected.
    /// </remarks>
    internal static class PlatformVerifierRunner
    {
        /// <summary>
        /// Longest built path accepted from a platform: the longest chain a server may send plus
        /// the anchor the platform appends.
        /// </summary>
        internal const int MaxPathLength = ServerCertificateVerifier.MaxChainLength + 1;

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

            if (limits.Abandoned >= limits.MaxAbandoned)
                return Fail(CertificateVerificationStatus.Invalid, "platform verifier unresponsive");

            var copy = new byte[chainDer.Count][];
            for (int i = 0; i < copy.Length; i++)
            {
                var der = chainDer[i];
                if (der == null || der.Length == 0)
                    return Fail(CertificateVerificationStatus.Invalid, "malformed certificate in chain");
                copy[i] = (byte[])der.Clone();
            }

            // #922: the thread bound counts every call whose thread exists, not only timed-out ones,
            // so concurrent handshakes cannot start verifier threads without limit.
            if (!limits.TryEnterRunning())
                return Fail(CertificateVerificationStatus.Invalid, "platform verifier busy");

            // From here the slot belongs to the worker (Execute's finally returns it) once Start
            // succeeds; until then this method returns it.
            bool started = false;
            try
            {
                var call = new Call(verifier, copy, host, verificationTimeUtc, limits);
                var worker = new Thread(call.Execute) { IsBackground = true, Name = "TurboHTTP certificate verifier" };
                try
                {
                    worker.Start();
                    started = true;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    return Fail(CertificateVerificationStatus.Invalid,
                        "platform verifier could not start: " + ex.GetType().Name);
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
                return Fail(CertificateVerificationStatus.Invalid, "platform verifier timed out");
            }

            if (call.Error != null)
            {
                return Fail(CertificateVerificationStatus.Invalid,
                    "platform verifier failed: " + call.Error.GetType().Name);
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
