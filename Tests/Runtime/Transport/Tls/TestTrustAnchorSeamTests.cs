using System;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;
using Certs = TurboHTTP.Tests.Transport.Tls.ChainValidationTestCertificates;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #924: test trust anchors exist only in a build with the test define. Unity compiles this assembly only
    /// with UNITY_INCLUDE_TESTS, so a Unity run (and the unit harness) shows the seam present; the shipped half
    /// runs in Tools~/unit-tests/Shipped, which compiles this file without the define against the package as a
    /// release player compiles it. The seam is reached by reflection because that build has none to link.
    /// </summary>
    [TestFixture]
    public class TestTrustAnchorSeamTests
    {
#if UNITY_INCLUDE_TESTS || TURBOHTTP_DEV_HARNESS
        private static readonly bool SeamCompiled = true;
#else
        private static readonly bool SeamCompiled = false;
#endif

        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        private static readonly DateTime Now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private byte[][] _savedAnchors;

        [SetUp]
        public void SetUp()
        {
            _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();
        }

        [TearDown]
        public void TearDown()
        {
            Method("RestoreTestTrustAnchors")?.Invoke(null, new object[] { _savedAnchors });
        }

        [TestCase("AddTestTrustAnchor")]
        [TestCase("RestoreTestTrustAnchors")]
        [TestCase("VerifyWithX509Chain")]
        public void AnchorMember_ExistsOnlyWithTheTestDefine(string name)
        {
            Assert.AreEqual(SeamCompiled, Method(name) != null, name);
        }

        [Test]
        public void Anchor_IsNotHonoured_WithoutTheTestDefine()
        {
            Method("AddTestTrustAnchor")?.Invoke(null, new object[] { Certs.RootA });

            int calls = 0;
            PlatformCertificateVerifier rejecting = (chain, host, time) =>
            {
                calls++;
                return CertificateVerificationResult.Rejected(CertificateVerificationStatus.UntrustedRoot, "platform");
            };
            // A chain to the anchor, on a platform whose verifier takes no anchors (iOS, Android).
            var result = ServerCertificateVerifier.Verify(new[] { Certs.LeafLocalhost }, "localhost", Now, rejecting,
                new PlatformVerifierLimits(TimeSpan.FromSeconds(30), 4));

            Assert.AreEqual(SeamCompiled ? 0 : 1, calls, "platform verifier calls");
            if (!SeamCompiled)
            {
                Assert.AreEqual(CertificateVerificationStatus.UntrustedRoot, result.Status, result.Detail);
                Assert.AreEqual("platform", result.Detail);
                Assert.IsEmpty(ServerCertificateVerifier.SnapshotTestTrustAnchors());
            }
        }

        private static MethodInfo Method(string name) => typeof(ServerCertificateVerifier).GetMethod(name, AnyStatic);
    }
}
