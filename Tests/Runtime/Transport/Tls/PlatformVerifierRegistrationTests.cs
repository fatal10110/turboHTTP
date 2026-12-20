using System;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #924: registering a platform verifier reports whether that verifier is the installed one, so
    /// <c>AndroidTrustManagerVerifier.EnsureRegistered</c> fails closed when another verifier holds
    /// the slot. Drives the explicit-slot seam; the process-wide slot is never written.
    /// </summary>
    [TestFixture]
    public class PlatformVerifierRegistrationTests
    {
        private static CertificateVerificationResult Mine(byte[][] chainDer, string host, DateTime verificationTimeUtc)
            => CertificateVerificationResult.Rejected(CertificateVerificationStatus.Invalid, "mine");

        private static CertificateVerificationResult Other(byte[][] chainDer, string host, DateTime verificationTimeUtc)
            => CertificateVerificationResult.Rejected(CertificateVerificationStatus.Invalid, "other");

        [Test]
        public void Install_ReportsFailure_WhenAnotherVerifierIsInstalled()
        {
            PlatformCertificateVerifier other = Other;
            PlatformCertificateVerifier slot = other;

            Assert.IsFalse(ServerCertificateVerifier.InstallPlatformVerifier(ref slot, Mine),
                "a different installed verifier must be reported, not silently accepted");
            Assert.AreSame(other, slot, "the installed verifier is left in place");
        }

        [Test]
        public void Install_InstallsIntoAnEmptySlot()
        {
            PlatformCertificateVerifier slot = null;

            Assert.IsTrue(ServerCertificateVerifier.InstallPlatformVerifier(ref slot, Mine));
            Assert.IsTrue(slot == (PlatformCertificateVerifier)Mine, "the slot holds the registered verifier");
        }

        [Test]
        public void Install_IsIdempotent_ForTheSameVerifier()
        {
            PlatformCertificateVerifier slot = null;
            Assert.IsTrue(ServerCertificateVerifier.InstallPlatformVerifier(ref slot, Mine));
            var first = slot;

            // A second registration converts the method group to a new, equal delegate.
            Assert.IsTrue(ServerCertificateVerifier.InstallPlatformVerifier(ref slot, Mine),
                "re-registering the installed verifier is success");
            Assert.AreSame(first, slot);
        }

        [Test]
        public void Require_Throws_AndLeavesSlot_WhenAnotherVerifierIsInstalled()
        {
            PlatformCertificateVerifier other = Other;
            PlatformCertificateVerifier slot = other;

            Assert.Throws<InvalidOperationException>(
                () => ServerCertificateVerifier.RequirePlatformVerifier(ref slot, Mine),
                "a foreign verifier in the slot must fail the registration closed");
            Assert.AreSame(other, slot, "the installed verifier is left in place");

            Assert.Throws<InvalidOperationException>(
                () => ServerCertificateVerifier.RequirePlatformVerifier(ref slot, Mine),
                "every later registration keeps failing");
        }

        [Test]
        public void Require_Succeeds_ForAnEmptySlotAndForTheSameVerifier()
        {
            PlatformCertificateVerifier slot = null;

            Assert.DoesNotThrow(() => ServerCertificateVerifier.RequirePlatformVerifier(ref slot, Mine));
            Assert.IsTrue(slot == (PlatformCertificateVerifier)Mine, "the slot holds the registered verifier");
            Assert.DoesNotThrow(() => ServerCertificateVerifier.RequirePlatformVerifier(ref slot, Mine),
                "re-registering the installed verifier is success");
        }

        [Test]
        public void Install_RejectsNull()
        {
            PlatformCertificateVerifier slot = null;
            Assert.Throws<ArgumentNullException>(() => ServerCertificateVerifier.InstallPlatformVerifier(ref slot, null));
            Assert.IsNull(slot);
        }
    }
}
