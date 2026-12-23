#if UNITY_INCLUDE_TESTS || TURBOHTTP_DEV_HARNESS
#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// The test trust anchors and the X509Chain engine that serves them where the platform verifier cannot
    /// (#924). Unity sets UNITY_INCLUDE_TESTS for every assembly of the Editor and of a test player; the
    /// Tools~ harnesses and the player smoke set TURBOHTTP_DEV_HARNESS. A shipped player sets neither, so
    /// none of this is in it.
    /// </summary>
    internal static partial class ServerCertificateVerifier
    {
        private static readonly object TestAnchorLock = new object();

        // Copy-on-write snapshot: written under TestAnchorLock, read lock-free with Volatile.
        private static byte[][] s_testTrustAnchors = Array.Empty<byte[]>();

        /// <summary>
        /// Test fixtures only: trust <paramref name="der"/> as an additional anchor, process-wide,
        /// until <see cref="RestoreTestTrustAnchors"/> removes it.
        /// </summary>
        internal static void AddTestTrustAnchor(byte[] der)
        {
            if (der == null || der.Length == 0)
                throw new ArgumentException("A DER certificate is required.", nameof(der));

            lock (TestAnchorLock)
            {
                var current = s_testTrustAnchors;
                foreach (var existing in current)
                {
                    if (SameBytes(existing, der))
                        return;
                }

                var next = new byte[current.Length + 1][];
                Array.Copy(current, next, current.Length);
                next[current.Length] = (byte[])der.Clone();
                Volatile.Write(ref s_testTrustAnchors, next);
            }

            // Anchors make BouncyCastle selectable on Linux (TlsProviderSelector.IsBouncyCastleUsable, #934).
            TlsPlatformCapabilities.Invalidate();
        }

        /// <summary>Test fixtures only: replace the anchors (null or empty clears them).</summary>
        internal static void RestoreTestTrustAnchors(byte[][] snapshot)
        {
            lock (TestAnchorLock)
            {
                Volatile.Write(ref s_testTrustAnchors, snapshot ?? Array.Empty<byte[]>());
            }

            TlsPlatformCapabilities.Invalidate();
        }

        /// <summary>
        /// The chain policy: revocation off (decision A), bounded fetch, the given time. Test anchors
        /// make an unknown root acceptable to <see cref="X509Chain.Build"/> only; the result is still
        /// rejected unless that root is one of the anchors.
        /// </summary>
        internal static void ConfigurePolicy(
            X509ChainPolicy policy, DateTime verificationTimeUtc, bool hasTestAnchors)
        {
            policy.RevocationMode = X509RevocationMode.NoCheck;
            policy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            policy.UrlRetrievalTimeout = UrlRetrievalTimeout;
            policy.VerificationTime = verificationTimeUtc.ToLocalTime();
            // EKU is chained like SslStream's server validation: every CA on the path must allow
            // serverAuth, so a clientAuth-only intermediate cannot issue a usable server leaf.
            policy.ApplicationPolicy.Add(new Oid(ServerAuthOid));
            policy.VerificationFlags = hasTestAnchors
                ? X509VerificationFlags.AllowUnknownCertificateAuthority
                : X509VerificationFlags.NoFlag;
        }

        private static CertificateVerificationResult VerifyWithX509Chain(
            IReadOnlyList<byte[]> chainDer, DateTime verificationTimeUtc, byte[][] anchors)
        {
            var owned = new List<X509Certificate2>(chainDer.Count + anchors.Length);
            X509Chain chain = null;
            try
            {
                X509Certificate2 leaf;
                try
                {
                    leaf = new X509Certificate2(chainDer[0]);
                    owned.Add(leaf);
                    chain = new X509Chain();
                    ConfigurePolicy(chain.ChainPolicy, verificationTimeUtc, anchors.Length > 0);

                    for (int i = 1; i < chainDer.Count; i++)
                    {
                        var intermediate = new X509Certificate2(chainDer[i]);
                        owned.Add(intermediate);
                        chain.ChainPolicy.ExtraStore.Add(intermediate);
                    }

                    foreach (var anchorDer in anchors)
                    {
                        var anchor = new X509Certificate2(anchorDer);
                        owned.Add(anchor);
                        chain.ChainPolicy.ExtraStore.Add(anchor);
                    }
                }
                catch (CryptographicException)
                {
                    return Fail(CertificateVerificationStatus.Invalid, "malformed certificate in chain");
                }
                catch (ArgumentException)
                {
                    return Fail(CertificateVerificationStatus.Invalid, "malformed certificate in chain");
                }

                // The return value is ignored on purpose: the status flags decide, so that
                // AllowUnknownCertificateAuthority (test anchors only) never accepts a foreign root.
                chain.Build(leaf);

                var elements = chain.ChainElements;
                if (elements.Count == 0)
                    return Fail(CertificateVerificationStatus.Invalid, "no certificate path");

                var flags = X509ChainStatusFlags.NoError;
                foreach (var status in chain.ChainStatus)
                    flags |= status.Status;

                var path = new byte[elements.Count][];
                for (int i = 0; i < elements.Count; i++)
                {
                    var element = elements[i];
                    foreach (var status in element.ChainElementStatus)
                        flags |= status.Status;
                    path[i] = element.Certificate.RawData;
                    owned.Add(element.Certificate);
                }

                // Revocation is off by decision; these flags carry no path error.
                flags &= ~(X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation);

                if ((flags & X509ChainStatusFlags.UntrustedRoot) != 0 && IsTestAnchor(path[path.Length - 1], anchors))
                    flags &= ~X509ChainStatusFlags.UntrustedRoot;

                if (flags == X509ChainStatusFlags.NoError)
                    return CertificateVerificationResult.Trusted(path);

                const X509ChainStatusFlags untrusted =
                    X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;
                if ((flags & untrusted) != 0)
                    return Fail(CertificateVerificationStatus.UntrustedRoot, flags.ToString());

                if ((flags & ~(X509ChainStatusFlags.NotTimeValid | X509ChainStatusFlags.NotTimeNested)) == 0)
                    return Fail(CertificateVerificationStatus.NotTimeValid, flags.ToString());

                return Fail(CertificateVerificationStatus.Invalid, flags.ToString());
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Broad on purpose: platform chain engines do not limit themselves to
                // CryptographicException (Unity Mono's X509ChainImplMono.Build rethrows as
                // ArgumentException, keys it cannot handle raise NotSupportedException). Any failure
                // to evaluate the path is a certificate rejection, never a transient I/O error.
                return Fail(CertificateVerificationStatus.Invalid, "chain evaluation failed: " + ex.GetType().Name);
            }
            finally
            {
                chain?.Reset();
                chain?.Dispose();
                foreach (var cert in owned)
                    cert.Dispose();
            }
        }

        private static bool IsTestAnchor(byte[] root, byte[][] anchors)
        {
            foreach (var anchor in anchors)
            {
                if (SameBytes(anchor, root))
                    return true;
            }
            return false;
        }
    }
}
#endif
