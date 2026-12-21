using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #921: an OS without <c>SecTrustEvaluateWithError</c> (before macOS 10.14 / iOS 12) fails closed
    /// with a distinct unsupported-OS rejection, never a trusted result. The evaluation is injected,
    /// so no Security.framework call runs and the tests run on every platform.
    /// </summary>
    [TestFixture]
    public class MacSecTrustVerifierFallbackTests
    {
        private static readonly IntPtr FakeTrust = new IntPtr(0x1000);

        [Test]
        public void MissingEntryPoint_IsUnsupportedOs_AndRejectedWithTheMinimumOs()
        {
            var owned = new List<IntPtr>();
            int osStatus = -1;
            int code = MacSecTrustVerifier.EvaluateTrust(FakeTrust, MissingSymbol, owned, ref osStatus);

            Assert.AreEqual(AppleTrustVerifier.ResultUnsupportedOs, code);
            Assert.AreEqual(0, osStatus);
            Assert.IsEmpty(owned, "No CFError exists to release when the call never ran.");

            var result = AppleTrustVerifier.Rejection(code, osStatus);
            Assert.IsFalse(result.IsTrusted, "A missing SecTrustEvaluateWithError must never be trusted.");
            Assert.AreEqual(CertificateVerificationStatus.NoVerifier, result.Status);
            StringAssert.Contains("SecTrustEvaluateWithError is unavailable", result.Detail);
            StringAssert.Contains("macOS 10.14", result.Detail);
        }

        [Test]
        public void UnsupportedOsCode_IsDistinct_AndNeverTrusted()
        {
            int[] others =
            {
                AppleTrustVerifier.ResultNotSet, AppleTrustVerifier.ResultTrusted,
                AppleTrustVerifier.ResultUntrustedRoot, AppleTrustVerifier.ResultNotTimeValid,
                AppleTrustVerifier.ResultInvalid, AppleTrustVerifier.ResultBridgeError,
            };
            CollectionAssert.DoesNotContain(others, AppleTrustVerifier.ResultUnsupportedOs);

            var bridgeResult = AppleTrustVerifier.FromNative(AppleTrustVerifier.ResultUnsupportedOs, 0, IntPtr.Zero, 0);
            Assert.IsFalse(bridgeResult.IsTrusted, "The iOS bridge's unsupported-OS code must be a rejection.");
            Assert.AreEqual(CertificateVerificationStatus.NoVerifier, bridgeResult.Status);
        }

        [TestCase((byte)0)]
        [TestCase((byte)2)]
        [TestCase((byte)0xFF)]
        public void EvaluationNotExactlyTrue_IsRejected(byte returned)
        {
            var owned = new List<IntPtr>();
            int osStatus = -1;
            int code = MacSecTrustVerifier.EvaluateTrust(FakeTrust, (IntPtr trust, out IntPtr error) =>
            {
                error = IntPtr.Zero;
                return returned;
            }, owned, ref osStatus);

            Assert.AreNotEqual(AppleTrustVerifier.ResultTrusted, code);
            Assert.AreEqual(AppleTrustVerifier.ResultInvalid, code, "No CFError maps to an invalid chain.");
            Assert.IsFalse(AppleTrustVerifier.Rejection(code, osStatus).IsTrusted);
        }

        [Test]
        public void EvaluationTrue_IsTrusted_AndPassesTheTrustThrough()
        {
            var owned = new List<IntPtr>();
            int osStatus = -1;
            IntPtr seen = IntPtr.Zero;
            int code = MacSecTrustVerifier.EvaluateTrust(FakeTrust, (IntPtr trust, out IntPtr error) =>
            {
                seen = trust;
                error = IntPtr.Zero;
                return 1;
            }, owned, ref osStatus);

            Assert.AreEqual(AppleTrustVerifier.ResultTrusted, code);
            Assert.AreEqual(FakeTrust, seen);
            Assert.AreEqual(0, osStatus);
        }

        [Test]
        public void OtherImportFailures_StillPropagate_ForTheRunnerToReject()
        {
            var owned = new List<IntPtr>();
            int osStatus = 0;
            Assert.Throws<DllNotFoundException>(() => MacSecTrustVerifier.EvaluateTrust(
                FakeTrust, (IntPtr trust, out IntPtr error) => throw new DllNotFoundException("Security"),
                owned, ref osStatus));
        }

        private static byte MissingSymbol(IntPtr trust, out IntPtr error)
            => throw new EntryPointNotFoundException("SecTrustEvaluateWithError");
    }
}
