using System;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;
using Win = TurboHTTP.Transport.Tls.WindowsCertificateVerifier;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #938: the <c>dwFlags</c> the Windows verifier passes to <c>CertGetCertificateChain</c>, and when
    /// it lets Windows download a missing root. Values are the wincrypt.h ones, written out here so a
    /// wrong constant in the verifier fails too. Runs on every OS with a fake pass; what crypt32 does
    /// with the flags needs a Windows host.
    /// </summary>
    [TestFixture]
    public class WindowsChainFlagsTests
    {
        private const uint CacheOnlyUrlRetrieval = 0x00000004;
        private const uint DisableAuthRootAutoUpdate = 0x00000100;
        private const uint DisableAia = 0x00002000;

        // CERT_CHAIN_REVOCATION_CHECK_END_CERT, _CHAIN, _CHAIN_EXCLUDE_ROOT and _OCSP_CERT.
        private const uint RevocationChecks = 0x10000000 | 0x20000000 | 0x40000000 | 0x04000000;

        private static readonly CertificateVerificationResult Untrusted =
            CertificateVerificationResult.Rejected(CertificateVerificationStatus.UntrustedRoot, "first pass");

        private static readonly CertificateVerificationResult Trusted =
            CertificateVerificationResult.Trusted(new[] { new byte[] { 1 } });

        [Test]
        public void CachedPass_DownloadsNothing()
        {
            Assert.AreEqual(CacheOnlyUrlRetrieval | DisableAia, Win.CachedChainFlags);
        }

        [Test]
        public void RootDownloadPass_BlocksOnlyAia()
        {
            Assert.AreEqual(DisableAia, Win.RootDownloadChainFlags);
            Assert.AreEqual(0u, Win.RootDownloadChainFlags & (DisableAuthRootAutoUpdate | CacheOnlyUrlRetrieval));
        }

        [Test]
        public void NoPass_RequestsARevocationCheck()
        {
            Assert.AreEqual(0u, (Win.CachedChainFlags | Win.RootDownloadChainFlags) & RevocationChecks);
        }

        [Test]
        public void HungDownloads_CannotReachTheAbandonedLimit()
        {
            Assert.Less(Win.MaxRootDownloads, PlatformVerifierLimits.Default.MaxAbandoned);
            Assert.Less(Win.RootDownloadWait, PlatformVerifierLimits.Default.Timeout);
        }

        [Test]
        public void UntrustedRoot_IsEvaluatedAgainWithADownload()
        {
            var passes = new List<uint>();
            using var downloads = new SemaphoreSlim(1, 1);

            var result = Win.RunPasses(
                flags =>
                {
                    passes.Add(flags);
                    Assert.AreEqual(passes.Count == 1 ? 1 : 0, downloads.CurrentCount, "only the second pass takes a place");
                    return passes.Count == 1 ? Untrusted : Trusted;
                },
                true, downloads, TimeSpan.Zero);

            Assert.IsTrue(result.IsTrusted);
            CollectionAssert.AreEqual(new[] { Win.CachedChainFlags, Win.RootDownloadChainFlags }, passes);
            Assert.AreEqual(1, downloads.CurrentCount, "the place is returned");
        }

        [Test]
        public void SecondPass_StillUntrusted_IsRejected()
        {
            using var downloads = new SemaphoreSlim(1, 1);

            var result = Win.RunPasses(_ => Untrusted, true, downloads, TimeSpan.Zero);

            Assert.AreEqual(CertificateVerificationStatus.UntrustedRoot, result.Status);
        }

        [TestCase((int)CertificateVerificationStatus.Trusted)]
        [TestCase((int)CertificateVerificationStatus.NotTimeValid)]
        [TestCase((int)CertificateVerificationStatus.Invalid)]
        public void OtherOutcome_NeedsNoDownload(int status)
        {
            var expected = (CertificateVerificationStatus)status;
            var passes = new List<uint>();
            using var downloads = new SemaphoreSlim(1, 1);

            var result = Win.RunPasses(
                flags =>
                {
                    passes.Add(flags);
                    return expected == CertificateVerificationStatus.Trusted
                        ? Trusted
                        : CertificateVerificationResult.Rejected(expected, null);
                },
                true, downloads, TimeSpan.Zero);

            Assert.AreEqual(expected, result.Status);
            CollectionAssert.AreEqual(new[] { Win.CachedChainFlags }, passes);
        }

        [Test]
        public void TestAnchors_NeverDownload()
        {
            var passes = new List<uint>();
            using var downloads = new SemaphoreSlim(1, 1);

            var result = Win.RunPasses(
                flags =>
                {
                    passes.Add(flags);
                    return Untrusted;
                },
                false, downloads, TimeSpan.Zero);

            Assert.AreEqual(CertificateVerificationStatus.UntrustedRoot, result.Status);
            CollectionAssert.AreEqual(new[] { Win.CachedChainFlags }, passes);
        }

        [Test]
        public void NoFreeDownload_KeepsTheFirstRejection()
        {
            int passes = 0;
            using var downloads = new SemaphoreSlim(0, 1);

            var result = Win.RunPasses(
                _ =>
                {
                    passes++;
                    return Untrusted;
                },
                true, downloads, TimeSpan.Zero);

            Assert.AreEqual(CertificateVerificationStatus.UntrustedRoot, result.Status);
            Assert.AreEqual(1, passes);
            Assert.AreEqual(0, downloads.CurrentCount, "nothing taken, nothing returned");
        }

        [Test]
        public void SecondPassThrows_ReturnsThePlace()
        {
            int passes = 0;
            using var downloads = new SemaphoreSlim(1, 1);

            Assert.Throws<FormatException>(() => Win.RunPasses(
                _ => ++passes == 1 ? Untrusted : throw new FormatException(), true, downloads, TimeSpan.Zero));

            Assert.AreEqual(1, downloads.CurrentCount);
        }
    }
}
