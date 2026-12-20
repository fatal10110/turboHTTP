#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Threading;
using TurboHTTP.Core;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Diagnostics snapshot of the TLS providers on the current runtime, taken by
    /// <see cref="TlsPlatformCapabilities.GetSummary"/>. A copy does not change: call
    /// <see cref="TlsPlatformCapabilities.GetSummary"/> again for the current state. Diagnostic only:
    /// no field changes which provider a <see cref="TlsBackend"/> selects.
    /// </summary>
    public readonly struct TlsPlatformCapabilitySummary
    {
        /// <summary>
        /// Whether the built-in <c>SslStream</c> provider could be obtained on this runtime. It is true
        /// on every supported runtime (the provider's type initializer does not throw), and it does not
        /// mean a handshake succeeded: see <see cref="IsSystemTlsKnownBroken"/> for recorded failures.
        /// </summary>
        public readonly bool IsSystemTlsAvailable;
        /// <summary>
        /// The <see cref="ITlsProvider.ProviderName"/> of the built-in <c>SslStream</c> provider
        /// (<c>SslStream</c>), or <c>Unavailable (</c><i>exception type</i><c>)</c> when it could not be obtained.
        /// </summary>
        public readonly string SystemProviderDescription;
        /// <summary>
        /// Whether the <c>SslStream</c> provider offers ALPN on this runtime
        /// (<see cref="ITlsProvider.IsAlpnSupported"/>). False means HTTP/2 over TLS is negotiated only
        /// with <see cref="TlsBackend.BouncyCastle"/>; HTTP/1.1 works either way. This is the field that
        /// differs between runtimes: false where the class library ignores the ALPN options (Unity's
        /// Mono class library, mono#12880).
        /// </summary>
        public readonly bool IsSystemAlpnExpected;
        /// <summary>
        /// Whether <see cref="TlsBackend.BouncyCastle"/> can be selected:
        /// <see cref="TlsProviderSelector.IsBouncyCastleAvailable"/> (the BouncyCastle module is in the
        /// build and registered, and the platform has a certificate verifier for it, which Linux lacks).
        /// </summary>
        public readonly bool IsBouncyCastleAvailable;
        /// <summary>
        /// Whether the latest recorded <c>SslStream</c> outcome in this play session is a platform-level
        /// TLS failure (a missing TLS API, AOT code or native library), as opposed to a certificate,
        /// negotiation or network failure. Every <c>SslStream</c> handshake records its outcome, whichever
        /// component started it; a later successful handshake clears the flag, and so does the start of a
        /// play session. Auto never switches providers because of it.
        /// </summary>
        public readonly bool IsSystemTlsKnownBroken;

        /// <summary>
        /// <see cref="TlsBackend.SslStream"/> when <see cref="IsSystemTlsAvailable"/> and not
        /// <see cref="IsSystemTlsKnownBroken"/>, otherwise <see cref="TlsBackend.Auto"/>. Both resolve to
        /// the same <c>SslStream</c> provider, so the value carries no provider choice: Auto there fails
        /// closed instead of switching. It is never <see cref="TlsBackend.BouncyCastle"/>, because
        /// BouncyCastle is explicit opt-in (Auto never selects it), not because it lacks validation: it
        /// validates chains through the OS verifiers. It does not consider
        /// <see cref="IsSystemAlpnExpected"/>; select BouncyCastle explicitly when HTTP/2 needs it.
        /// </summary>
        public readonly TlsBackend RecommendedBackend;

        internal TlsPlatformCapabilitySummary(
            bool isSystemTlsAvailable,
            string systemProviderDescription,
            bool isSystemAlpnExpected,
            bool isBouncyCastleAvailable,
            bool isSystemTlsKnownBroken,
            TlsBackend recommendedBackend)
        {
            IsSystemTlsAvailable = isSystemTlsAvailable;
            SystemProviderDescription = systemProviderDescription ?? "Unavailable";
            IsSystemAlpnExpected = isSystemAlpnExpected;
            IsBouncyCastleAvailable = isBouncyCastleAvailable;
            IsSystemTlsKnownBroken = isSystemTlsKnownBroken;
            RecommendedBackend = recommendedBackend;
        }

        /// <inheritdoc/>
        public override string ToString() =>
            $"TLS Capabilities - SystemAvailable={IsSystemTlsAvailable}, " +
            $"SystemProvider={SystemProviderDescription}, " +
            $"SystemAlpnExpected={IsSystemAlpnExpected}, " +
            $"SystemKnownBroken={IsSystemTlsKnownBroken}, " +
            $"BouncyCastleAvailable={IsBouncyCastleAvailable}, " +
            $"Recommended={RecommendedBackend}";
    }

    /// <summary>
    /// Evaluates TLS capability diagnostics for startup logs and tests. Not used by the request hot
    /// path. The summary is cached until something it reports changes: every recorded SslStream
    /// viability transition (#930, #935) and a BouncyCastle registration clear the cache, so the next
    /// <see cref="GetSummary"/> re-evaluates.
    /// </summary>
    public static class TlsPlatformCapabilities
    {
        private static readonly object s_lock = new object();
        // volatile: ensures GetSummary() reads the freshest Lazy<T> reference written by
        // RefreshForTesting() under s_lock. Without volatile, ARM IL2CPP may observe a stale
        // s_cached reference, bypassing a test-triggered refresh. Lazy<ExecutionAndPublication>
        // is itself thread-safe for concurrent .Value reads once a reference is observed.
        private static volatile Lazy<TlsPlatformCapabilitySummary> s_cached = CreateLazy();

        /// <summary>
        /// Returns the current capability summary: a snapshot, re-evaluated after every change it
        /// reports. Keep calling it instead of storing an earlier result.
        /// </summary>
        public static TlsPlatformCapabilitySummary GetSummary() => s_cached.Value;

        /// <summary>
        /// Returns a one-line capability summary suitable for startup diagnostics.
        /// </summary>
        public static string GetDiagnosticSummary() => GetSummary().ToString();

        /// <summary>
        /// Clears the cached capability snapshot so the next <see cref="GetSummary"/>
        /// call re-evaluates the environment. Intended for tests.
        /// </summary>
        internal static void RefreshForTesting() => Invalidate();

        /// <summary>
        /// Clears the cached capability snapshot; called when the BouncyCastle provider registers
        /// after a summary was already taken, so the summary does not keep reporting it missing,
        /// and on each SslStream viability transition recorded by <see cref="TlsProviderSelector"/>
        /// (#930), so <see cref="TlsPlatformCapabilitySummary.IsSystemTlsKnownBroken"/> and the
        /// recommended backend follow failures recorded after the first summary.
        /// </summary>
        internal static void Invalidate()
        {
            lock (s_lock)
            {
                s_cached = CreateLazy();
            }
        }

        private static Lazy<TlsPlatformCapabilitySummary> CreateLazy() =>
            new Lazy<TlsPlatformCapabilitySummary>(
                Evaluate,
                LazyThreadSafetyMode.ExecutionAndPublication);

        private static TlsPlatformCapabilitySummary Evaluate()
        {
            bool isSystemTlsAvailable = TryGetSystemTlsCapabilities(
                out string systemProviderDescription,
                out bool isSystemAlpnExpected);

            bool isBouncyCastleAvailable = TlsProviderSelector.IsBouncyCastleAvailable();
            bool isSystemTlsKnownBroken = TlsProviderSelector.IsSslStreamKnownBroken();

            var recommendedBackend = SelectRecommendedBackend(
                isSystemTlsAvailable,
                isSystemTlsKnownBroken);

            return new TlsPlatformCapabilitySummary(
                isSystemTlsAvailable,
                systemProviderDescription,
                isSystemAlpnExpected,
                isBouncyCastleAvailable,
                isSystemTlsKnownBroken,
                recommendedBackend);
        }

        private static bool TryGetSystemTlsCapabilities(
            out string providerDescription,
            out bool alpnExpected)
        {
            providerDescription = "Unavailable";
            alpnExpected = false;

            try
            {
                var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
                if (provider == null)
                    return false;

                providerDescription = provider.ProviderName;
                alpnExpected = SafeIsAlpnSupported(provider);
                return true;
            }
            catch (Exception ex)
            {
                // Conservative evaluation: if probing fails for any reason (a platform TLS gap or
                // anything else), do not report system TLS as available.
                providerDescription = $"Unavailable ({ex.GetType().Name})";
                return false;
            }
        }

        private static bool SafeIsAlpnSupported(ITlsProvider provider)
        {
            try
            {
                return provider.IsAlpnSupported();
            }
            catch
            {
                return false;
            }
        }

        private static TlsBackend SelectRecommendedBackend(
            bool systemTlsAvailable,
            bool systemTlsKnownBroken)
        {
            if (systemTlsAvailable && !systemTlsKnownBroken)
                return TlsBackend.SslStream;

            // No usable system TLS. Never recommend BouncyCastle: it is explicit opt-in only (Auto never
            // selects another provider, #34, #110). Return Auto, which fails closed with a
            // PlatformNotSupportedException instead of silently switching.
            return TlsBackend.Auto;
        }
    }
}
