#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.IO;
using System.Threading;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Selects the appropriate TLS provider based on platform and configuration.
    /// </summary>
    public static class TlsProviderSelector
    {
        // Provider registry keyed by backend (#933), indexed by the TlsBackend value; the Auto slot
        // stays empty (Auto is a selection policy, not a provider). The BouncyCastle provider is
        // registered by the TurboHTTP.Transport.BouncyCastle assembly at startup
        // (BouncyCastleModuleRegistration, #196). No by-name type lookup: that assembly compiles
        // only when the project defines TURBOHTTP_BOUNCYCASTLE, and a lookup by string is invisible
        // to UnityLinker (#186). An empty SslStream slot means the built-in SslStreamTlsProvider.
        // Elements are written with Interlocked.Exchange and read with Volatile.Read: registration
        // runs on the main thread, reads on connection threads (ARM64 / 32-bit IL2CPP memory model).
        private static readonly ITlsProvider[] s_registered = new ITlsProvider[(int)TlsBackend.BouncyCastle + 1];

        internal const string BouncyCastleDefine = "TURBOHTTP_BOUNCYCASTLE";

        // SslStream handshake viability state, diagnostics only (never changes provider routing).
        // 0 = not yet probed, 1 = viable (handshake succeeded), 2 = platform TLS failure observed.
        // The latest recorded outcome wins (#935): written only by SslStreamTlsProvider.WrapAsync after
        // each handshake (every caller: pool, CONNECT tunnel, WebSocket) and by GetAutoProvider when
        // SslStream cannot be obtained; cleared per play session (RawSocketTransport.EnsureRegistered).
        // Interlocked writes, Volatile reads (ARM64 / 32-bit IL2CPP memory model).
        private static int _sslStreamViabilityState;

        // Volatile backing field ensures writes from the main thread are visible to
        // connection pool threads on ARM IL2CPP without requiring a lock on every read.
        private static Action<string> _diagnosticLogger;

        /// <summary>
        /// Optional diagnostic logger. When set, receives one-line messages describing
        /// TLS provider selection events (first-use selection and capability fallbacks).
        /// Defaults to null (silent).
        /// </summary>
        /// <remarks>
        /// Set once during application startup, before any TLS connections are established.
        /// Setting this concurrently with active connections may cause sporadic missed log
        /// messages on the first provider transition. Example usage:
        /// <c>TlsProviderSelector.DiagnosticLogger = msg => Debug.Log(msg);</c>
        /// </remarks>
        public static Action<string> DiagnosticLogger
        {
            get => Volatile.Read(ref _diagnosticLogger);
            set => Volatile.Write(ref _diagnosticLogger, value);
        }

        /// <summary>
        /// Invokes <see cref="DiagnosticLogger"/>. Diagnostics never change control flow (#932): the
        /// callers run inside the connection's handshake try/catch, where a throwing logger would
        /// fail a successful handshake or replace the real TLS error, so its exceptions are dropped.
        /// </summary>
        private static void Log(string message)
        {
            var logger = DiagnosticLogger;
            if (logger == null)
                return;

            try
            {
                logger(message);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Swallowed on purpose: a user logger must not affect the connection.
            }
        }

        /// <summary>
        /// Get the TLS provider for the specified backend strategy.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// <see cref="TlsBackend.BouncyCastle"/> is selected but its provider is not in the build, or this
        /// platform cannot verify its server certificates (Linux; see <see cref="IsBouncyCastleAvailable"/>).
        /// </exception>
        /// <exception cref="PlatformNotSupportedException">
        /// <see cref="TlsBackend.Auto"/> is selected and SslStream is unavailable on this runtime.
        /// </exception>
        public static ITlsProvider GetProvider(TlsBackend backend = TlsBackend.Auto)
        {
            switch (backend)
            {
                case TlsBackend.SslStream:
                    return GetSslStreamProvider();

                case TlsBackend.BouncyCastle:
                    return GetBouncyCastleProvider(ServerCertificateVerifier.CurrentPlatform);

                case TlsBackend.Auto:
                default:
                    return GetAutoProvider();
            }
        }

        private static ITlsProvider GetSslStreamProvider()
        {
            return Volatile.Read(ref s_registered[(int)TlsBackend.SslStream]) ?? SslStreamTlsProvider.Instance;
        }

        /// <summary>
        /// Check if BouncyCastle TLS provider is available without throwing: true once the
        /// TurboHTTP.Transport.BouncyCastle assembly (compiled only when the project defines
        /// <c>TURBOHTTP_BOUNCYCASTLE</c>) has registered its provider, except on Linux (Editor and
        /// standalone player): there is no platform certificate verifier there, so BouncyCastle would
        /// reject every server certificate, and selecting it fails before connecting (#934).
        /// </summary>
        public static bool IsBouncyCastleAvailable()
        {
            return IsBouncyCastleUsable(
                Volatile.Read(ref s_registered[(int)TlsBackend.BouncyCastle]),
                ServerCertificateVerifier.CurrentPlatform,
                HasTestTrustAnchors());
        }

        /// <summary>
        /// Message of the <see cref="InvalidOperationException"/> for a BouncyCastle selection the build
        /// lacks (#934): the define is the only remedy, since without it the module's types do not exist.
        /// </summary>
        internal const string BouncyCastleMissingMessage =
            "TlsBackend.BouncyCastle is selected but the BouncyCastle TLS provider is not in this build. It is " +
            "opt-in: add " + BouncyCastleDefine + " to Player Settings > Scripting Define Symbols for this " +
            "build target, so the TurboHTTP.Transport.BouncyCastle assembly compiles and registers its " +
            "provider at startup; or use TlsBackend.Auto or TlsBackend.SslStream.";

        /// <summary>
        /// True when <paramref name="registered"/> can serve <see cref="TlsBackend.BouncyCastle"/> on
        /// <paramref name="platform"/> (#934): the built-in BouncyCastle provider verifies chains through
        /// <see cref="ServerCertificateVerifier"/>, which has no verifier on Linux
        /// (<see cref="ServerCertificateVerifier.LinuxUnsupportedDetail"/>), so it is refused there: the
        /// verifier rejects every chain. The exception is <paramref name="testTrustAnchors"/>: loopback
        /// fixtures and the interop harnesses register test anchors
        /// (<c>ServerCertificateVerifier.AddTestTrustAnchor</c>, compiled only for tests and harnesses), and
        /// the verifier then accepts only chains to those anchors, so it no longer rejects every chain. A
        /// shipped build has none. Selection only: certificate verification itself is unchanged.
        /// </summary>
        internal static bool IsBouncyCastleUsable(
            ITlsProvider registered, VerifierPlatform platform, bool testTrustAnchors = false)
        {
            if (registered == null)
                return false;
            return platform != VerifierPlatform.Linux || testTrustAnchors ||
                !(registered is IBuiltInTlsProvider builtIn && builtIn.Backend == TlsBackend.BouncyCastle);
        }

        private static bool HasTestTrustAnchors() =>
            ServerCertificateVerifier.SnapshotTestTrustAnchors().Length > 0;

        private static ITlsProvider GetBouncyCastleProvider(VerifierPlatform platform)
        {
            var provider = Volatile.Read(ref s_registered[(int)TlsBackend.BouncyCastle]);
            if (provider == null)
                throw new InvalidOperationException(BouncyCastleMissingMessage);

            // Fail before any socket instead of after a full connect and most of a handshake (#934):
            // the verifier would reject every chain here.
            if (!IsBouncyCastleUsable(provider, platform, HasTestTrustAnchors()))
                throw new InvalidOperationException(ServerCertificateVerifier.LinuxUnsupportedDetail + ".");

            return provider;
        }

        /// <summary>
        /// The provider registered for <paramref name="backend"/> (null when none), whether or not this
        /// platform can use it. Internal, for test fixtures that check the module is in the build.
        /// </summary>
        internal static ITlsProvider GetRegisteredProvider(TlsBackend backend) =>
            Volatile.Read(ref s_registered[SlotOf(backend)]);

        /// <summary>
        /// Registers the provider for <paramref name="backend"/> (#933); idempotent. The
        /// TurboHTTP.Transport.BouncyCastle assembly registers <see cref="TlsBackend.BouncyCastle"/>
        /// at startup. Registering only makes the backend resolvable when it is selected:
        /// <see cref="TlsBackend.Auto"/> never selects BouncyCastle. A provider registered for
        /// <see cref="TlsBackend.SslStream"/> replaces the built-in one, also for Auto, so it must
        /// validate certificates as strictly as the platform does.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="provider"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="backend"/> is Auto or not a defined backend.</exception>
        internal static void Register(TlsBackend backend, ITlsProvider provider)
        {
            if (provider == null)
                throw new ArgumentNullException(nameof(provider));
            int slot = SlotOf(backend);
            if (!ReferenceEquals(Interlocked.Exchange(ref s_registered[slot], provider), provider))
                TlsPlatformCapabilities.Invalidate();
        }

        /// <summary>
        /// Replaces the provider registered for <paramref name="backend"/> (null clears it) and
        /// returns the previous one. Internal, for testing only.
        /// </summary>
        internal static ITlsProvider ExchangeProviderForTesting(TlsBackend backend, ITlsProvider provider)
        {
            var previous = Interlocked.Exchange(ref s_registered[SlotOf(backend)], provider);
            TlsPlatformCapabilities.Invalidate();
            return previous;
        }

        /// <summary>
        /// Replaces the registered BouncyCastle provider (null clears it) and returns the previous
        /// one. Internal, for testing only.
        /// </summary>
        internal static ITlsProvider ExchangeBouncyCastleProviderForTesting(ITlsProvider provider) =>
            ExchangeProviderForTesting(TlsBackend.BouncyCastle, provider);

        private static int SlotOf(TlsBackend backend)
        {
            switch (backend)
            {
                case TlsBackend.SslStream:
                case TlsBackend.BouncyCastle:
                    return (int)backend;
                default:
                    throw new ArgumentException(
                        "A provider is registered for a concrete backend, not " + backend + ".", nameof(backend));
            }
        }

        /// <summary>
        /// <see cref="GetProvider"/> for a connection (#906): a backend that cannot be resolved
        /// fails as a <see cref="TlsHandshakeException"/>, so the transport reports it without
        /// switching on BCL types. A BouncyCastle selection without the module, or on a platform that
        /// cannot verify its certificates (Linux, #934), is <see cref="TlsFailureCategory.Configuration"/>; Auto without a usable SslStream is
        /// <see cref="TlsFailureCategory.PlatformCapability"/>. Auto never falls back to another provider.
        /// </summary>
        internal static ITlsProvider ResolveProvider(TlsBackend backend) =>
            ResolveProvider(backend, ServerCertificateVerifier.CurrentPlatform);

        /// <summary>
        /// <see cref="ResolveProvider(TlsBackend)"/> as on <paramref name="platform"/> (#934). Internal,
        /// so tests can resolve as on Linux from any host.
        /// </summary>
        internal static ITlsProvider ResolveProvider(TlsBackend backend, VerifierPlatform platform)
        {
            try
            {
                return backend == TlsBackend.BouncyCastle
                    ? GetBouncyCastleProvider(platform)
                    : GetProvider(backend);
            }
            catch (InvalidOperationException ex)
            {
                throw new TlsHandshakeException(TlsFailureCategory.Configuration, ex.Message, ex);
            }
            catch (PlatformNotSupportedException ex)
            {
                throw new TlsHandshakeException(TlsFailureCategory.PlatformCapability, ex.Message, ex);
            }
        }

        /// <summary>
        /// True only for the built-in SslStream provider (#933): identity by
        /// <see cref="IBuiltInTlsProvider.Backend"/>, never by <see cref="ITlsProvider.ProviderName"/>.
        /// </summary>
        internal static bool IsSslStreamProvider(ITlsProvider provider) =>
            provider is IBuiltInTlsProvider builtIn && builtIn.Backend == TlsBackend.SslStream;

        /// <summary>
        /// True when the latest recorded SslStream outcome is a platform-level TLS failure (a failed
        /// handshake of the built-in provider, or Auto unable to obtain it). A later successful
        /// handshake clears it, and so does the start of a play session (#935). Diagnostic only
        /// (surfaced by <see cref="TlsPlatformCapabilities"/>): no backend switches providers because of it.
        /// </summary>
        internal static bool IsSslStreamKnownBroken() =>
            Volatile.Read(ref _sslStreamViabilityState) == 2;

        /// <summary>
        /// Record a successful SslStream handshake (called by <see cref="SslStreamTlsProvider.WrapAsync"/>).
        /// Moves unknown or broken to viable, so a transient platform failure is not reported forever
        /// (#935). On a transition it clears the cached <see cref="TlsPlatformCapabilities"/> summary
        /// first (#930), then logs once per transition; a handshake on an already viable state only reads.
        /// </summary>
        internal static void MarkSslStreamViable()
        {
            if (Volatile.Read(ref _sslStreamViabilityState) == 1)
                return;

            int prev = Interlocked.Exchange(ref _sslStreamViabilityState, 1);
            if (prev == 1)
                return;

            TlsPlatformCapabilities.Invalidate();
            Log(prev == 0
                ? "[TurboHTTP TLS] Provider selected: SslStream (first successful handshake)."
                : "[TurboHTTP TLS] SslStream: handshake succeeded after a platform TLS failure; known-broken cleared.");
        }

        /// <summary>
        /// Record a platform-level TLS failure for diagnostics. Uses Exchange, so the latest outcome
        /// wins over a concurrent success; a later success clears it again (<see cref="MarkSslStreamViable"/>).
        /// Logs on each transition with the failure type. The failure still propagates to the caller:
        /// Auto mode never retries on another provider. A transition clears the cached
        /// <see cref="TlsPlatformCapabilities"/> summary first (#930).
        /// </summary>
        internal static void MarkSslStreamBroken(Exception reason = null)
        {
            int prev = Interlocked.Exchange(ref _sslStreamViabilityState, 2);
            if (prev == 2)
                return;

            TlsPlatformCapabilities.Invalidate();
            Log("[TurboHTTP TLS] SslStream: platform TLS failure (" +
                (reason != null ? UnwrapPlatformException(reason).GetType().Name : "unknown") +
                "); Auto mode does not switch providers, the error is reported to the caller.");
        }

        /// <summary>
        /// Record a failed SslStream handshake (called by <see cref="SslStreamTlsProvider.WrapAsync"/>
        /// with the exception it rethrows): only a platform-level failure
        /// (<see cref="IsPlatformTlsException"/>) marks SslStream broken. A certificate verdict,
        /// negotiation alert, I/O error, timeout or cancellation leaves the state as it is.
        /// </summary>
        internal static void RecordSslStreamHandshakeFailure(Exception failure)
        {
            if (IsPlatformTlsException(failure))
                MarkSslStreamBroken(failure);
        }

        /// <summary>
        /// Clears the recorded SslStream viability. Called at the start of each play session by
        /// <c>RawSocketTransport.EnsureRegistered</c> (the bootstrap runs it at SubsystemRegistration,
        /// also with Enter Play Mode without a domain reload), and by tests.
        /// </summary>
        internal static void ResetProbeState()
        {
            Interlocked.Exchange(ref _sslStreamViabilityState, 0);
            TlsPlatformCapabilities.Invalidate();
        }

        /// <summary>
        /// Returns true if the given exception indicates a platform-level TLS failure
        /// (SslStream is fundamentally broken on this runtime), as opposed to a
        /// normal handshake error (bad cert, network down, timeout).
        /// Used for diagnostics only; it never selects or switches a TLS provider.
        /// </summary>
        internal static bool IsPlatformTlsException(Exception ex)
        {
            if (ex == null)
                return false;

            // A provider that already classified the failure (#906) is the authority.
            if (ex is TlsHandshakeException classified)
                return classified.Category == TlsFailureCategory.PlatformCapability;

            ex = UnwrapPlatformException(ex);

            // NotSupportedException is a supertype of PlatformNotSupportedException; it is included
            // because some Unity/Mono runtimes throw the base type when ALPN options are unsupported.
            // Known false-positive risk: NotSupportedException from half-closed stream writes is
            // also matched. This only affects the diagnostic label, never provider routing.
            return ex is PlatformNotSupportedException
                || ex is NotSupportedException
                || ex is TypeLoadException
                || ex is TypeInitializationException
                || ex is MissingMethodException
                || ex is EntryPointNotFoundException
                || ex is FileNotFoundException
                || ex is DllNotFoundException;
        }

        private static Exception UnwrapPlatformException(Exception ex)
        {
            // TurboHTTP calls the TLS APIs directly (no reflection since #303). A TargetInvocationException
            // can still surface from inside the runtime's own TLS stack; it and a single-task
            // AggregateException (Task-based handshakes) wrap the real exception this label reports.
            if (ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null)
                return tie.InnerException;
            if (ex is AggregateException agg && agg.InnerExceptions.Count == 1)
                return agg.InnerExceptions[0];
            // The diagnostic label names the platform failure a provider classified (#906).
            if (ex is TlsHandshakeException classified && classified.InnerException != null)
                return classified.InnerException;
            return ex;
        }

        /// <summary>
        /// Auto-selection logic (fail closed).
        ///
        /// Auto mode picks the TLS provider before the handshake and never picks one without
        /// full certificate chain validation; a failed handshake (certificate, authentication,
        /// network or platform capability) propagates to the caller with no runtime
        /// catch-and-retry on another provider. BouncyCastle validates chains through
        /// <see cref="ServerCertificateVerifier"/> with the OS verifier (Windows crypt32, macOS and
        /// iOS SecTrust, the Android trust manager; the mobile and macOS ones are not yet
        /// device-validated) and rejects every certificate on Linux, which has none (#33, #239,
        /// #248). Auto therefore always returns SslStream and throws when it is unavailable;
        /// BouncyCastle is used only when <see cref="TlsBackend.BouncyCastle"/> is selected explicitly.
        /// </summary>
        private static ITlsProvider GetAutoProvider()
        {
            if (TryGetSslStreamProvider(out var sslStreamProvider))
                return sslStreamProvider;

            Log("[TurboHTTP TLS] SslStream unavailable at initialization; " +
                "Auto mode does not fall back to another provider.");
            var unavailable = new PlatformNotSupportedException(
                "No usable TLS provider for TlsBackend.Auto: SslStream is unavailable on this runtime, " +
                "and Auto never selects a provider without full certificate chain validation. " +
                "BouncyCastle is used only when TlsBackend.BouncyCastle is selected explicitly.");
            // Recorded here, the one place every resolver (pool, tunnel, WebSocket) reaches (#935).
            MarkSslStreamBroken(unavailable);
            throw unavailable;
        }

        private static bool TryGetSslStreamProvider(out ITlsProvider provider)
        {
            try
            {
                provider = GetSslStreamProvider();
                return provider != null;
            }
            catch (Exception ex) when (IsPlatformTlsException(ex))
            {
                provider = null;
                return false;
            }
        }
    }
}
