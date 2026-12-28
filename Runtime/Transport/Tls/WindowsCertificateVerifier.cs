using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Server certificate path validation through Windows crypt32 (#248), the
    /// <see cref="PlatformCertificateVerifier"/> of the Windows Editor and Windows players:
    /// <c>CertGetCertificateChain</c> with the serverAuth usage required of the whole path (RFC 5280
    /// 4.2.1.12), then <c>CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_SSL)</c> for the host.
    /// </summary>
    /// <remarks>
    /// <para>The chain engine uses the current user's trust store (which includes the machine
    /// roots, enterprise roots and the disallowed store), at the caller's verification time, with
    /// revocation off (decision A) and no AIA fetch.</para>
    /// <para>A chain is evaluated with cached data first. Only when that finds no trusted root, a second
    /// pass lets Windows download a missing root of its own root program (#938). The caller stops
    /// waiting at <see cref="PlatformVerifierLimits.Timeout"/>, but nothing cancels the download, and
    /// Microsoft documents <c>dwUrlRetrievalTimeout</c> of this call for revocation only. So
    /// <see cref="MaxRootDownloads"/> keeps downloads that hang below the limit of abandoned calls,
    /// which rejects every host. Whether a hung download delays other calls inside crypt32 is not
    /// documented and was not checked.</para>
    /// <para>Test anchors (loopback fixtures only) run through a private chain engine whose
    /// exclusive root store holds exactly those anchors, without the second pass; production
    /// registers none.</para>
    /// <para>Every handle (stores, certificate context, engine, chain context) is released once in
    /// <c>finally</c>. Compiled on every platform (the import resolves on first call), installed
    /// only on Windows.</para>
    /// <para>No unsafe code (#860): byte arrays and blittable structs go to crypt32 through the
    /// P/Invoke marshaller (pinned for the call), the pointers nested inside a parameter struct are
    /// a pinned <see cref="GCHandle"/> or unmanaged memory freed in <c>finally</c>, and crypt32's
    /// output is read with <see cref="Marshal"/>.</para>
    /// </remarks>
    internal static class WindowsCertificateVerifier
    {
        private const string Crypt32 = "crypt32.dll";

        private const uint X509AsnEncoding = 0x00000001;
        private const uint Pkcs7AsnEncoding = 0x00010000;
        private const uint CertStoreAddAlways = 4;
        private const uint UsageMatchTypeAnd = 0;
        private const uint CertChainCacheOnlyUrlRetrieval = 0x00000004;
        private const uint CertChainDisableAia = 0x00002000;
        private const uint AuthTypeServer = 2;
        private const uint CertChainPolicyIgnoreAllRevUnknownFlags = 0x00000F00;
        private const uint MaxCertificateBytes = 64 * 1024;

        /// <summary>
        /// <c>dwFlags</c> of <c>CertGetCertificateChain</c> for the first pass, which downloads nothing.
        /// No revocation flag (decision A).
        /// </summary>
        internal const uint CachedChainFlags = CertChainCacheOnlyUrlRetrieval | CertChainDisableAia;

        /// <summary>
        /// The flags of the second pass. Neither <c>CERT_CHAIN_DISABLE_AUTH_ROOT_AUTO_UPDATE</c> nor
        /// <c>CERT_CHAIN_CACHE_ONLY_URL_RETRIEVAL</c>: Microsoft documents both as blocking the
        /// download of a missing root (#938). AIA has its own flag and stays off.
        /// </summary>
        internal const uint RootDownloadChainFlags = CertChainDisableAia;

        /// <summary>
        /// Second passes that may run at once. Below <see cref="PlatformVerifierLimits.MaxAbandoned"/>:
        /// at that many abandoned calls every verification of the process is rejected, and a server
        /// with an unknown root could cause that on a network that blocks the download.
        /// </summary>
        internal const int MaxRootDownloads = 3;

        /// <summary>
        /// Longest wait for a free second pass, for parallel first requests to a host whose root is
        /// missing. When it ends without a place the chain is rejected, also if the root arrives later.
        /// Well under <see cref="PlatformVerifierLimits.Timeout"/>: a waiting call always returns.
        /// </summary>
        internal static readonly TimeSpan RootDownloadWait = TimeSpan.FromSeconds(3);

        /// <summary>The free second passes. Never disposed: it lives for the process.</summary>
        internal static readonly SemaphoreSlim RootDownloads = new SemaphoreSlim(MaxRootDownloads, MaxRootDownloads);

        /// <summary>One evaluation of a chain with the given <c>dwFlags</c>.</summary>
        internal delegate CertificateVerificationResult ChainPass(uint chainFlags);

        private static readonly IntPtr CertStoreProvMemory = (IntPtr)2;
        private static readonly IntPtr CertChainPolicySsl = (IntPtr)4;

        // id-kp-serverAuth as the NUL-terminated ANSI string crypt32 expects.
        private static readonly byte[] ServerAuthOidAnsi =
            System.Text.Encoding.ASCII.GetBytes(ServerCertificateVerifier.ServerAuthOid + "\0");

        // CERT_TRUST_STATUS.dwErrorStatus bits (wincrypt.h).
        internal const uint TrustIsNotTimeValid = 0x00000001;
        internal const uint TrustIsNotTimeNested = 0x00000002;
        internal const uint TrustIsRevoked = 0x00000004;
        internal const uint TrustIsNotSignatureValid = 0x00000008;
        internal const uint TrustIsNotValidForUsage = 0x00000010;
        internal const uint TrustIsUntrustedRoot = 0x00000020;
        internal const uint TrustRevocationStatusUnknown = 0x00000040;
        internal const uint TrustInvalidNameConstraints = 0x00000800;
        internal const uint TrustHasNotSupportedNameConstraint = 0x00001000;
        internal const uint TrustHasNotDefinedNameConstraint = 0x00002000;
        internal const uint TrustHasNotPermittedNameConstraint = 0x00004000;
        internal const uint TrustHasExcludedNameConstraint = 0x00008000;
        internal const uint TrustIsPartialChain = 0x00010000;
        internal const uint TrustIsOfflineRevocation = 0x01000000;

        private const uint NameConstraintErrors = TrustInvalidNameConstraints | TrustHasNotSupportedNameConstraint
            | TrustHasNotDefinedNameConstraint | TrustHasNotPermittedNameConstraint | TrustHasExcludedNameConstraint;

        // CERT_CHAIN_POLICY_STATUS.dwError values (winerror.h).
        internal const uint CertEExpired = 0x800B0101;
        internal const uint CertEUntrustedRoot = 0x800B0109;
        internal const uint CertEChaining = 0x800B010A;
        internal const uint CertECnNoMatch = 0x800B010F;

        /// <summary>Evaluates the chain with crypt32 (see the class remarks).</summary>
        internal static CertificateVerificationResult Verify(
            byte[][] chainDer, string host, DateTime verificationTimeUtc)
            => Evaluate(chainDer, host, verificationTimeUtc, ServerCertificateVerifier.SnapshotTestTrustAnchors());

        /// <summary>
        /// <see cref="Verify"/> with explicit test anchors: when there are any they are the only
        /// trusted roots, otherwise the platform store is.
        /// </summary>
        internal static CertificateVerificationResult Evaluate(
            byte[][] chainDer, string host, DateTime verificationTimeUtc, byte[][] testAnchors)
            => RunPasses(
                flags => EvaluatePass(chainDer, host, verificationTimeUtc, testAnchors, flags),
                testAnchors == null || testAnchors.Length == 0,
                RootDownloads,
                RootDownloadWait);

        /// <summary>
        /// Runs <paramref name="pass"/> with cached data, and once more with
        /// <see cref="RootDownloadChainFlags"/> when no trusted root was found and
        /// <paramref name="downloads"/> has a free place within <paramref name="wait"/>. Both passes make
        /// the same checks; without the second one the first result, a rejection, stands.
        /// </summary>
        internal static CertificateVerificationResult RunPasses(
            ChainPass pass, bool allowRootDownload, SemaphoreSlim downloads, TimeSpan wait)
        {
            var cached = pass(CachedChainFlags);
            if (cached.Status != CertificateVerificationStatus.UntrustedRoot || !allowRootDownload)
                return cached;

            // Blocks a verifier thread, never a pool thread (PlatformVerifierThread).
            if (!downloads.Wait(wait))
                return cached;
            try
            {
                return pass(RootDownloadChainFlags);
            }
            finally
            {
                downloads.Release();
            }
        }

        private static CertificateVerificationResult EvaluatePass(
            byte[][] chainDer, string host, DateTime verificationTimeUtc, byte[][] testAnchors, uint chainFlags)
        {
            if (chainDer == null || chainDer.Length == 0)
                return Fail(CertificateVerificationStatus.Invalid, "empty certificate chain");
            if (string.IsNullOrEmpty(host))
                return Fail(CertificateVerificationStatus.Invalid, "no target host for the platform verifier");

            IntPtr extraStore = IntPtr.Zero;
            IntPtr anchorStore = IntPtr.Zero;
            IntPtr engine = IntPtr.Zero;
            IntPtr leaf = IntPtr.Zero;
            IntPtr chain = IntPtr.Zero;
            try
            {
                extraStore = CertOpenStore(CertStoreProvMemory, 0, IntPtr.Zero, 0, IntPtr.Zero);
                if (extraStore == IntPtr.Zero)
                    return Fail(CertificateVerificationStatus.Invalid, "crypt32: could not open a memory store");

                for (int i = 0; i < chainDer.Length; i++)
                {
                    bool added = i == 0
                        ? AddCertificate(extraStore, chainDer[i], out leaf)
                        : AddCertificate(extraStore, chainDer[i]);
                    if (!added)
                        return Fail(CertificateVerificationStatus.Invalid, "malformed certificate in chain");
                }

                uint timeoutMs = (uint)ServerCertificateVerifier.UrlRetrievalTimeout.TotalMilliseconds;
                if (testAnchors != null && testAnchors.Length > 0)
                {
                    anchorStore = CertOpenStore(CertStoreProvMemory, 0, IntPtr.Zero, 0, IntPtr.Zero);
                    if (anchorStore == IntPtr.Zero)
                        return Fail(CertificateVerificationStatus.Invalid, "crypt32: could not open a memory store");
                    foreach (var anchor in testAnchors)
                    {
                        if (!AddCertificate(anchorStore, anchor))
                            return Fail(CertificateVerificationStatus.Invalid, "malformed test anchor");
                    }

                    var config = new CERT_CHAIN_ENGINE_CONFIG
                    {
                        cbSize = (uint)Marshal.SizeOf<CERT_CHAIN_ENGINE_CONFIG>(),
                        dwFlags = CertChainCacheOnlyUrlRetrieval,
                        dwUrlRetrievalTimeout = timeoutMs,
                        hExclusiveRoot = anchorStore,
                    };
                    if (CertCreateCertificateChainEngine(ref config, out engine) == 0 || engine == IntPtr.Zero)
                    {
                        engine = IntPtr.Zero;
                        return Fail(CertificateVerificationStatus.Invalid, "crypt32: could not create the test-anchor chain engine");
                    }
                }

                long fileTime = verificationTimeUtc.ToUniversalTime().ToFileTimeUtc();
                bool built;
                // The OID string and the one-entry array pointing at it stay pinned for the call.
                var oid = GCHandle.Alloc(ServerAuthOidAnsi, GCHandleType.Pinned);
                var usage = default(GCHandle);
                try
                {
                    usage = GCHandle.Alloc(new[] { oid.AddrOfPinnedObject() }, GCHandleType.Pinned);
                    var para = new CERT_CHAIN_PARA
                    {
                        cbSize = (uint)Marshal.SizeOf<CERT_CHAIN_PARA>(),
                        dwUrlRetrievalTimeout = timeoutMs,
                    };
                    para.RequestedUsage.dwType = UsageMatchTypeAnd;
                    para.RequestedUsage.Usage.cUsageIdentifier = 1;
                    para.RequestedUsage.Usage.rgpszUsageIdentifier = usage.AddrOfPinnedObject();

                    built = CertGetCertificateChain(engine, leaf, ref fileTime, extraStore, ref para, chainFlags,
                        IntPtr.Zero, out chain) != 0 && chain != IntPtr.Zero;
                }
                finally
                {
                    if (usage.IsAllocated)
                        usage.Free();
                    oid.Free();
                }

                if (!built)
                    return Map(false, 0, false, 0, null);

                uint errorStatus = Marshal.PtrToStructure<CERT_CHAIN_CONTEXT>(chain).TrustStatus.dwErrorStatus;
                if (PathErrors(errorStatus) != 0)
                    return Map(true, errorStatus, false, 0, null);

                bool policyEvaluated;
                uint policyError;
                // The server name and the SSL extra parameters live in unmanaged memory for the call.
                IntPtr serverName = IntPtr.Zero;
                IntPtr sslPara = IntPtr.Zero;
                try
                {
                    serverName = Marshal.StringToHGlobalUni(host);
                    var ssl = new SSL_EXTRA_CERT_CHAIN_POLICY_PARA
                    {
                        cbSize = (uint)Marshal.SizeOf<SSL_EXTRA_CERT_CHAIN_POLICY_PARA>(),
                        dwAuthType = AuthTypeServer,
                        fdwChecks = 0,
                        pwszServerName = serverName,
                    };
                    sslPara = Marshal.AllocHGlobal(Marshal.SizeOf<SSL_EXTRA_CERT_CHAIN_POLICY_PARA>());
                    Marshal.StructureToPtr(ssl, sslPara, false);
                    var policyPara = new CERT_CHAIN_POLICY_PARA
                    {
                        cbSize = (uint)Marshal.SizeOf<CERT_CHAIN_POLICY_PARA>(),
                        // Revocation is off by decision; nothing else is relaxed.
                        dwFlags = CertChainPolicyIgnoreAllRevUnknownFlags,
                        pvExtraPolicyPara = sslPara,
                    };
                    var status = new CERT_CHAIN_POLICY_STATUS { cbSize = (uint)Marshal.SizeOf<CERT_CHAIN_POLICY_STATUS>() };
                    policyEvaluated = CertVerifyCertificateChainPolicy(CertChainPolicySsl, chain, ref policyPara, ref status) != 0;
                    policyError = status.dwError;
                }
                finally
                {
                    if (sslPara != IntPtr.Zero)
                        Marshal.FreeHGlobal(sslPara);
                    if (serverName != IntPtr.Zero)
                        Marshal.FreeHGlobal(serverName);
                }

                byte[][] path = policyEvaluated && policyError == 0 ? ReadPath(chain) : null;
                return Map(true, errorStatus, policyEvaluated, policyError, path);
            }
            finally
            {
                if (chain != IntPtr.Zero)
                    CertFreeCertificateChain(chain);
                if (engine != IntPtr.Zero)
                    CertFreeCertificateChainEngine(engine);
                if (leaf != IntPtr.Zero)
                    CertFreeCertificateContext(leaf);
                if (anchorStore != IntPtr.Zero)
                    CertCloseStore(anchorStore, 0);
                if (extraStore != IntPtr.Zero)
                    CertCloseStore(extraStore, 0);
            }
        }

        /// <summary>
        /// Maps a crypt32 outcome to a result. Trusted only when the chain was built with no path
        /// error, the SSL policy ran and passed, and a path was read (#278: nothing defaults to
        /// success). Path errors map like the other verifiers: untrusted or partial chain first,
        /// then validity period only, anything else invalid.
        /// </summary>
        internal static CertificateVerificationResult Map(
            bool chainBuilt, uint chainErrorStatus, bool policyEvaluated, uint policyError, byte[][] path)
        {
            if (!chainBuilt)
                return Fail(CertificateVerificationStatus.Invalid, "crypt32: certificate chain could not be built");

            uint errors = PathErrors(chainErrorStatus);
            if (errors != 0)
            {
                string detail = $"crypt32 chain status 0x{errors:X8}"
                    + ((errors & NameConstraintErrors) != 0 ? " (name constraints)" : "");
                if ((errors & (TrustIsUntrustedRoot | TrustIsPartialChain)) != 0)
                    return Fail(CertificateVerificationStatus.UntrustedRoot, detail);
                if ((errors & ~(TrustIsNotTimeValid | TrustIsNotTimeNested)) == 0)
                    return Fail(CertificateVerificationStatus.NotTimeValid, detail);
                return Fail(CertificateVerificationStatus.Invalid, detail);
            }

            if (!policyEvaluated)
                return Fail(CertificateVerificationStatus.Invalid, "crypt32: SSL policy could not be evaluated");

            if (policyError != 0)
            {
                string detail = $"crypt32 SSL policy error 0x{policyError:X8}";
                switch (policyError)
                {
                    case CertEUntrustedRoot:
                    case CertEChaining:
                        return Fail(CertificateVerificationStatus.UntrustedRoot, detail);
                    case CertEExpired:
                        return Fail(CertificateVerificationStatus.NotTimeValid, detail);
                    case CertECnNoMatch:
                        return Fail(CertificateVerificationStatus.Invalid, detail + " (host name mismatch)");
                    default:
                        return Fail(CertificateVerificationStatus.Invalid, detail);
                }
            }

            if (path == null || path.Length == 0)
                return Fail(CertificateVerificationStatus.Invalid, "crypt32: no certificate path");

            return CertificateVerificationResult.Trusted(path);
        }

        // Revocation is off by decision (decision A); these bits carry no path error.
        private static uint PathErrors(uint errorStatus)
            => errorStatus & ~(TrustRevocationStatusUnknown | TrustIsOfflineRevocation);

        private static bool AddCertificate(IntPtr store, byte[] der)
        {
            if (der == null || der.Length == 0 || der.Length > MaxCertificateBytes)
                return false;
            return CertAddEncodedCertificateToStore(store, X509AsnEncoding | Pkcs7AsnEncoding, der,
                (uint)der.Length, CertStoreAddAlways, IntPtr.Zero) != 0;
        }

        // As above, also returning the store's copy of the certificate (the caller frees it).
        private static bool AddCertificate(IntPtr store, byte[] der, out IntPtr context)
        {
            context = IntPtr.Zero;
            if (der == null || der.Length == 0 || der.Length > MaxCertificateBytes)
                return false;
            IntPtr added = IntPtr.Zero;
            bool ok = CertAddEncodedCertificateToStoreWithContext(store, X509AsnEncoding | Pkcs7AsnEncoding, der,
                (uint)der.Length, CertStoreAddAlways, ref added) != 0;
            context = added;
            return ok;
        }

        // The path of the single simple chain, leaf first, root last, read from a CERT_CHAIN_CONTEXT.
        // Throws FormatException on any inconsistency; the runner turns that into a rejection.
        // Internal so tests check the wincrypt.h layouts on a hand-built context on any OS.
        internal static byte[][] ReadPath(IntPtr chainContext)
        {
            if (chainContext == IntPtr.Zero)
                throw new FormatException("crypt32 returned no chain context");
            var context = Marshal.PtrToStructure<CERT_CHAIN_CONTEXT>(chainContext);
            if (context.cChain != 1 || context.rgpChain == IntPtr.Zero)
                throw new FormatException("crypt32 returned no single certificate path");

            IntPtr simplePtr = Marshal.ReadIntPtr(context.rgpChain);
            if (simplePtr == IntPtr.Zero)
                throw new FormatException("crypt32 path length out of range");
            var simple = Marshal.PtrToStructure<CERT_SIMPLE_CHAIN>(simplePtr);
            if (simple.rgpElement == IntPtr.Zero
                || simple.cElement == 0 || simple.cElement > PlatformVerifierRunner.MaxPathLength)
                throw new FormatException("crypt32 path length out of range");

            var path = new byte[simple.cElement][];
            for (int i = 0; i < path.Length; i++)
            {
                IntPtr element = Marshal.ReadIntPtr(simple.rgpElement, i * IntPtr.Size);
                IntPtr certPtr = element != IntPtr.Zero
                    ? Marshal.PtrToStructure<CERT_CHAIN_ELEMENT>(element).pCertContext
                    : IntPtr.Zero;
                if (certPtr == IntPtr.Zero)
                    throw new FormatException("crypt32 path certificate out of range");
                var cert = Marshal.PtrToStructure<CERT_CONTEXT>(certPtr);
                if (cert.pbCertEncoded == IntPtr.Zero
                    || cert.cbCertEncoded == 0 || cert.cbCertEncoded > MaxCertificateBytes)
                    throw new FormatException("crypt32 path certificate out of range");

                path[i] = new byte[cert.cbCertEncoded];
                Marshal.Copy(cert.pbCertEncoded, path[i], 0, path[i].Length);
            }

            return path;
        }

        private static CertificateVerificationResult Fail(CertificateVerificationStatus status, string detail)
            => CertificateVerificationResult.Rejected(status, detail);

        // wincrypt.h layouts. Read-only structs declare only the leading fields this file reads.
        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_ENHKEY_USAGE
        {
            public uint cUsageIdentifier;
            public IntPtr rgpszUsageIdentifier;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_USAGE_MATCH
        {
            public uint dwType;
            public CERT_ENHKEY_USAGE Usage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_PARA
        {
            public uint cbSize;
            public CERT_USAGE_MATCH RequestedUsage;
            public CERT_USAGE_MATCH RequestedIssuancePolicy;
            public uint dwUrlRetrievalTimeout;
            public int fCheckRevocationFreshnessTime;
            public uint dwRevocationFreshnessTime;
            public IntPtr pftCacheResync;
            public IntPtr pStrongSignPara;
            public uint dwStrongSignFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_ENGINE_CONFIG
        {
            public uint cbSize;
            public IntPtr hRestrictedRoot;
            public IntPtr hRestrictedTrust;
            public IntPtr hRestrictedOther;
            public uint cAdditionalStore;
            public IntPtr rghAdditionalStore;
            public uint dwFlags;
            public uint dwUrlRetrievalTimeout;
            public uint MaximumCachedCertificates;
            public uint CycleDetectionModulus;
            public IntPtr hExclusiveRoot;
            public IntPtr hExclusiveTrustedPeople;
            public uint dwExclusiveFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_TRUST_STATUS
        {
            public uint dwErrorStatus;
            public uint dwInfoStatus;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_CONTEXT
        {
            public uint cbSize;
            public CERT_TRUST_STATUS TrustStatus;
            public uint cChain;
            public IntPtr rgpChain;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_SIMPLE_CHAIN
        {
            public uint cbSize;
            public CERT_TRUST_STATUS TrustStatus;
            public uint cElement;
            public IntPtr rgpElement;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_ELEMENT
        {
            public uint cbSize;
            public IntPtr pCertContext;
            public CERT_TRUST_STATUS TrustStatus;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CONTEXT
        {
            public uint dwCertEncodingType;
            public IntPtr pbCertEncoded;
            public uint cbCertEncoded;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_POLICY_PARA
        {
            public uint cbSize;
            public uint dwFlags;
            public IntPtr pvExtraPolicyPara;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SSL_EXTRA_CERT_CHAIN_POLICY_PARA
        {
            public uint cbSize;
            public uint dwAuthType;
            public uint fdwChecks;
            public IntPtr pwszServerName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_POLICY_STATUS
        {
            public uint cbSize;
            public uint dwError;
            public int lChainIndex;
            public int lElementIndex;
            public IntPtr pvExtraPolicyStatus;
        }

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern IntPtr CertOpenStore(
            IntPtr storeProvider, uint encodingType, IntPtr cryptProv, uint flags, IntPtr para);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern int CertCloseStore(IntPtr store, uint flags);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern int CertAddEncodedCertificateToStore(
            IntPtr store, uint encodingType, byte[] encoded, uint encodedLength, uint addDisposition, IntPtr context);

        [DllImport(Crypt32, EntryPoint = "CertAddEncodedCertificateToStore", ExactSpelling = true)]
        private static extern int CertAddEncodedCertificateToStoreWithContext(
            IntPtr store, uint encodingType, byte[] encoded, uint encodedLength, uint addDisposition, ref IntPtr context);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern int CertFreeCertificateContext(IntPtr context);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern int CertCreateCertificateChainEngine(ref CERT_CHAIN_ENGINE_CONFIG config, out IntPtr engine);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern void CertFreeCertificateChainEngine(IntPtr engine);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern int CertGetCertificateChain(
            IntPtr engine, IntPtr certContext, ref long time, IntPtr additionalStore, ref CERT_CHAIN_PARA para,
            uint flags, IntPtr reserved, out IntPtr chainContext);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern int CertVerifyCertificateChainPolicy(
            IntPtr policyOid, IntPtr chainContext, ref CERT_CHAIN_POLICY_PARA para, ref CERT_CHAIN_POLICY_STATUS status);

        [DllImport(Crypt32, ExactSpelling = true)]
        private static extern void CertFreeCertificateChain(IntPtr chainContext);
    }
}
