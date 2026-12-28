using NUnit.Framework;
using Win = TurboHTTP.Transport.Tls.WindowsCertificateVerifier;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #938: the <c>dwFlags</c> the Windows verifier passes to <c>CertGetCertificateChain</c>. Values
    /// are the wincrypt.h ones, written out here so a wrong constant in the verifier fails too. Runs
    /// on every OS; what crypt32 does with the flags needs a Windows host.
    /// </summary>
    [TestFixture]
    public class WindowsChainFlagsTests
    {
        private const uint CacheOnlyUrlRetrieval = 0x00000004;
        private const uint DisableAuthRootAutoUpdate = 0x00000100;
        private const uint DisableAia = 0x00002000;

        // CERT_CHAIN_REVOCATION_CHECK_END_CERT, _CHAIN, _CHAIN_EXCLUDE_ROOT and _OCSP_CERT.
        private const uint RevocationChecks = 0x10000000 | 0x20000000 | 0x40000000 | 0x04000000;

        [Test]
        public void ChainFlags_AreNoAiaOnly()
        {
            Assert.AreEqual(DisableAia, Win.ChainFlags);
        }

        [Test]
        public void ChainFlags_DoNotBlockADownloadOfAWindowsRoot()
        {
            Assert.AreEqual(0u, Win.ChainFlags & (DisableAuthRootAutoUpdate | CacheOnlyUrlRetrieval));
        }

        [Test]
        public void TestAnchorChainFlags_DownloadNothing()
        {
            Assert.AreEqual(CacheOnlyUrlRetrieval | DisableAia, Win.TestAnchorChainFlags);
        }

        [Test]
        public void ChainFlags_RequestNoRevocationCheck()
        {
            Assert.AreEqual(0u, (Win.ChainFlags | Win.TestAnchorChainFlags) & RevocationChecks);
        }
    }
}
