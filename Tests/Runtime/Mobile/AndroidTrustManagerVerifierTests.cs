using NUnit.Framework;
using TurboHTTP.Tests.Transport;
#if UNITY_ANDROID && !UNITY_EDITOR && TURBOHTTP_BOUNCYCASTLE
using System;
using System.Text;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.Transport.Tls;
using Certs = TurboHTTP.Tests.Transport.Tls.ChainValidationTestCertificates;
using Public = TurboHTTP.Tests.Transport.Tls.PublicChainTestCertificates;
#endif

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// #1370: the verdicts of the Android trust manager bridge (<c>AndroidTrustManagerVerifier</c>, the
    /// server certificate check of the BouncyCastle backend on Android) on committed chains. Runs only
    /// in an Android player built with TURBOHTTP_BOUNCYCASTLE, where the bridge is the installed
    /// platform verifier; no case opens a connection.
    /// </summary>
    /// <remarks>
    /// <para>Every case goes through <c>ServerCertificateVerifier.Verify</c>, as a handshake does. Its
    /// runner turns a hang, a thrown bridge and a refused start into <c>Invalid</c> too, so each
    /// rejection is checked by its detail, which names the step that rejected the chain.</para>
    /// <para>Each case writes one <c>[#1370]</c> line with its verdict to the test output, which the
    /// result XML of a device run keeps.</para>
    /// <para>Elsewhere one test stands for the fixture and skips, so a target that cannot run it adds
    /// one skip and not one per case.</para>
    /// </remarks>
    [TestFixture]
    public sealed class AndroidTrustManagerVerifierTests
    {
#if UNITY_ANDROID && !UNITY_EDITOR && TURBOHTTP_BOUNCYCASTLE
        // Details of AndroidTrustManagerVerifier, and of the guards in front of it.
        private const string ExpiredDetail = "Android trust manager: certificate outside its validity period";
        private const string UntrustedDetail = "Android trust manager rejected the chain";
        private const string MalformedDetail = "malformed certificate in chain";
        private const string EmptyChainDetail = "empty certificate chain";

        private const string WrongHost = "wrong.example.com";

        private byte[][] _savedAnchors;

        [SetUp]
        public void SetUp()
        {
            _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();
            // A registered test anchor would send the chain to X509Chain instead of the trust manager.
            ServerCertificateVerifier.RestoreTestTrustAnchors(null);
            TestRequirements.RequireBouncyCastle();
            Assert.IsTrue(ServerCertificateVerifier.UsesPlatformVerifier,
                "the module registration installs the Android trust manager verifier at startup");
        }

        [TearDown]
        public void TearDown()
        {
            ServerCertificateVerifier.RestoreTestTrustAnchors(_savedAnchors);
        }

        [Test]
        public void TrustedPublicChain_IsTrusted_WithThePathToThePlatformRoot()
        {
            DateTime now = RequireClockInsideThePublicLeafValidity();

            var result = Verify("trusted", Public.Host, Public.Leaf, Public.Intermediate);

            Public.AssertVerdict(result, now);
        }

        [Test]
        public void ExpiredLeaf_UnderATrustedRoot_IsNotTimeValid()
        {
            // Same host, intermediate and root as the trusted chain: only the validity period differs.
            Assert.Greater(DateTime.UtcNow, Public.ExpiredLeafNotAfterUtc,
                "the trust manager evaluates at the device clock, which is set before the leaf expired");

            var result = Verify("expired", Public.Host, Public.ExpiredLeaf, Public.Intermediate);

            AssertRejected(CertificateVerificationStatus.NotTimeValid, ExpiredDetail, result);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UntrustedRoot_IsUntrusted_AlsoWhenTheServerSendsTheRoot(bool rootSent)
        {
            var result = rootSent
                ? Verify("untrusted-root-sent", "localhost", Certs.LeafFromRogue, Certs.RogueRoot)
                : Verify("untrusted", "localhost", Certs.LeafFromRogue);

            AssertRejected(CertificateVerificationStatus.UntrustedRoot, UntrustedDetail, result);
        }

        [TestCase("not-a-certificate")]
        [TestCase("truncated")]
        [TestCase("text")]
        [TestCase("unterminated-pem")]
        [TestCase("length-past-the-end")]
        [TestCase("malformed-intermediate")]
        public void MalformedDer_IsInvalid(string input)
        {
            var result = Verify("malformed-" + input, Public.Host, MalformedChain(input));

            AssertRejected(CertificateVerificationStatus.Invalid, MalformedDetail, result);
        }

        // The guards in front of the bridge reject these: no empty certificate reaches the Java side.
        [TestCase("no-certificate", EmptyChainDetail)]
        [TestCase("empty-leaf", MalformedDetail)]
        [TestCase("empty-intermediate", MalformedDetail)]
        public void EmptyDer_IsInvalid(string input, string detail)
        {
            var result = Verify(input, Public.Host, EmptyChain(input));

            AssertRejected(CertificateVerificationStatus.Invalid, detail, result);
        }

        [Test]
        public void WrongHost_IsTrustedByTheTrustManager_AndRejectedByTheLeafCheck()
        {
            DateTime now = RequireClockInsideThePublicLeafValidity();

            // X509TrustManagerExtensions validates the path and leaves the host name to its caller, so
            // the leaf check that runs before it in the handshake is what rejects a wrong host.
            var result = Verify("wrong-host", WrongHost, Public.Leaf, Public.Intermediate);
            Public.AssertVerdict(result, now);

            Assert.DoesNotThrow(() => TlsHostnameValidationTests.InvokeValidateLeaf(Public.Leaf, Public.Host, now));
            string alert = TlsHostnameValidationTests.AssertTlsFatalAlert(
                () => TlsHostnameValidationTests.InvokeValidateLeaf(Public.Leaf, WrongHost, now));
            TestContext.Out.WriteLine("[#1370] case=wrong-host-leaf-check alert=" + alert);
            StringAssert.Contains("bad_certificate", alert);
        }

        [Test]
        public void RepeatedRejections_LeaveTheVerifierWorking()
        {
            DateTime now = RequireClockInsideThePublicLeafValidity();

            // Each call attaches and detaches its own thread: a Java exception or reference that a
            // rejection leaves behind would show up in a later call.
            for (int i = 0; i < 32; i++)
            {
                AssertRejected(CertificateVerificationStatus.Invalid, MalformedDetail,
                    ServerCertificateVerifier.Verify(MalformedChain("truncated"), Public.Host, now));
                AssertRejected(CertificateVerificationStatus.UntrustedRoot, UntrustedDetail,
                    ServerCertificateVerifier.Verify(new[] { Certs.LeafFromRogue }, "localhost", now));
            }

            Public.AssertVerdict(Verify("trusted-after-rejections", Public.Host, Public.Leaf, Public.Intermediate), now);
        }

        private static byte[][] MalformedChain(string input)
        {
            switch (input)
            {
                case "not-a-certificate":
                    return new[] { new byte[] { 0x30, 0x03, 0x02, 0x01, 0x00 } }; // SEQUENCE { INTEGER 0 }
                case "truncated":
                    return new[] { Half(Public.Leaf), Public.Intermediate };
                case "text":
                    return new[] { Encoding.ASCII.GetBytes("not a certificate") };
                case "unterminated-pem":
                    return new[] { Encoding.ASCII.GetBytes("-----BEGIN CERTIFICATE-----\nMIIB") };
                case "length-past-the-end":
                    return new[] { new byte[] { 0x30, 0x83, 0xFF, 0xFF, 0xFF, 0x30, 0x00 } }; // claims 16 MiB
                case "malformed-intermediate":
                    return new[] { Public.Leaf, Half(Public.Intermediate) };
                default:
                    throw new ArgumentOutOfRangeException(nameof(input), input, null);
            }
        }

        private static byte[][] EmptyChain(string input)
        {
            switch (input)
            {
                case "no-certificate":
                    return Array.Empty<byte[]>();
                case "empty-leaf":
                    return new[] { Array.Empty<byte>() };
                case "empty-intermediate":
                    return new[] { Public.Leaf, Array.Empty<byte>() };
                default:
                    throw new ArgumentOutOfRangeException(nameof(input), input, null);
            }
        }

        private static byte[] Half(byte[] der) => der.AsSpan(0, der.Length / 2).ToArray();

        /// <summary>
        /// The device clock, which the trust manager evaluates at (#897). Outside the leaf validity the
        /// chain cannot be trusted, so a case that expects Trusted fails here with what to do about it
        /// instead of passing on NotTimeValid.
        /// </summary>
        private static DateTime RequireClockInsideThePublicLeafValidity()
        {
            DateTime now = DateTime.UtcNow;
            Assert.AreEqual(CertificateVerificationStatus.Trusted, Public.ExpectedStatusAt(now),
                "The device clock " + now.ToString("o") + " is outside the validity of the public test leaf, " +
                Public.LeafNotBeforeUtc.ToString("o") + " to " + Public.LeafNotAfterUtc.ToString("o") +
                ": set the clock, or re-capture the chain as PublicChainTestCertificates describes.");
            return now;
        }

        private static CertificateVerificationResult Verify(string name, string host, params byte[][] chain)
        {
            var result = ServerCertificateVerifier.Verify(chain, host, DateTime.UtcNow);
            TestContext.Out.WriteLine("[#1370] case=" + name + " status=" + result.Status +
                " path=" + (result.Path == null ? 0 : result.Path.Length) + " detail=" + (result.Detail ?? "-"));
            return result;
        }

        private static void AssertRejected(
            CertificateVerificationStatus status, string detail, CertificateVerificationResult result)
        {
            Assert.AreEqual(status, result.Status, "Detail: " + result.Detail);
            Assert.AreEqual(detail, result.Detail);
            Assert.IsNull(result.Path, "a rejection carries no path");
        }
#else
        [Test]
        public void AndroidPlayerOnly()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            TestRequirements.IgnoreEnvironment("The Android trust manager verifier needs a player built with TURBOHTTP_BOUNCYCASTLE (#1370).");
#else
            TestRequirements.IgnoreEnvironment("The Android trust manager verifier runs only in an Android player (#1370).");
#endif
        }
#endif
    }
}
