using System;
using System.Runtime.InteropServices;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// Server certificate path validation through Apple's Security framework (#239):
    /// <c>Plugins/iOS/TurboHttpSecTrustVerifier.mm</c> evaluates the chain with
    /// <c>SecPolicyCreateSSL(true, host)</c>, network fetch disabled, against the system trust
    /// store, and returns the built path. A <see cref="PlatformCertificateVerifier"/>.
    /// </summary>
    /// <remarks>
    /// The macOS Editor and players run the same evaluation through
    /// <see cref="MacSecTrustVerifier"/> (Unity does not compile a loose <c>.mm</c> for them) and
    /// share the result codes and their mapping here (#248). The result buffer is allocated by the bridge and released here exactly once
    /// (<c>TurboHttp_SecTrustFree</c>), on every path. The buffer layout is native-endian
    /// <c>int32 count</c>, then per certificate <c>int32 length</c> and the DER bytes.
    /// Needs device validation (#99).
    /// </remarks>
    internal static class AppleTrustVerifier
    {
        /// <summary>
        /// Bridge result codes; keep in sync with <c>TurboHttpSecTrustVerifier.mm</c> (checked by
        /// <c>check_repo.py native</c>). Fail-closed convention (#278): 0 means "not set" and is a
        /// rejection; success is a distinctive non-zero value ("TRST"), so a zeroed or garbage
        /// return never reads as trusted.
        /// </summary>
        internal const int ResultNotSet = 0;
        internal const int ResultTrusted = 0x54525354;
        internal const int ResultUntrustedRoot = 1;
        internal const int ResultNotTimeValid = 2;
        internal const int ResultInvalid = 3;
        internal const int ResultBridgeError = 4;
        /// <summary>
        /// The OS lacks <c>SecTrustEvaluateWithError</c> (before macOS 10.14 / iOS 12): rejected with
        /// <see cref="CertificateVerificationStatus.NoVerifier"/> and <see cref="UnsupportedOsDetail"/>,
        /// never evaluated through the deprecated <c>SecTrustEvaluate</c> (#921).
        /// </summary>
        internal const int ResultUnsupportedOs = 5;

        /// <summary>Detail of the <see cref="ResultUnsupportedOs"/> rejection.</summary>
        internal const string UnsupportedOsDetail =
            "SecTrust: SecTrustEvaluateWithError is unavailable on this OS; certificate verification for " +
            "TlsBackend.BouncyCastle needs macOS 10.14 or iOS 12 or later, so every server certificate is rejected here";

#if UNITY_IOS && !UNITY_EDITOR
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [DllImport("__Internal")]
        private static extern int TurboHttp_SecTrustEvaluate(
            byte[] chainBytes, int[] lengths, int count,
            [MarshalAs(UnmanagedType.LPStr)] string host, double verifyTimeUnixSeconds,
            out IntPtr pathBuffer, out int pathBufferLength, out int osStatus);

        [DllImport("__Internal")]
        private static extern void TurboHttp_SecTrustFree(IntPtr buffer);

        /// <summary>Evaluates the chain with SecTrust (see the class remarks).</summary>
        internal static CertificateVerificationResult Verify(
            byte[][] chainDer, string host, DateTime verificationTimeUtc)
        {
            var lengths = new int[chainDer.Length];
            int total = 0;
            for (int i = 0; i < chainDer.Length; i++)
            {
                lengths[i] = chainDer[i].Length;
                total = checked(total + lengths[i]);
            }

            var flat = new byte[total];
            int offset = 0;
            foreach (var der in chainDer)
            {
                Buffer.BlockCopy(der, 0, flat, offset, der.Length);
                offset += der.Length;
            }

            // Unlike MacSecTrustVerifier (#1683), no test anchors are passed: the bridge has no option for
            // them and always evaluates against the system trust store. Nor is an empty chain or host
            // checked here: the bridge rejects both as kTurboTrustBridgeError before it evaluates, which
            // Rejection reports as Invalid. Neither difference can accept a chain the platform rejects.
            double verifyTime = (verificationTimeUtc.ToUniversalTime() - UnixEpoch).TotalSeconds;
            IntPtr pathBuffer = IntPtr.Zero;
            try
            {
                int code = TurboHttp_SecTrustEvaluate(flat, lengths, chainDer.Length, host, verifyTime,
                    out pathBuffer, out int pathBufferLength, out int osStatus);
                return FromNative(code, osStatus, pathBuffer, pathBufferLength);
            }
            finally
            {
                if (pathBuffer != IntPtr.Zero)
                    TurboHttp_SecTrustFree(pathBuffer);
            }
        }
#endif

        // SecBase.h codes that SecTrustEvaluateWithError reports in its CFError (OSStatus domain).
        internal const int ErrSecCertificateExpired = -67818;
        internal const int ErrSecCertificateNotValidYet = -67819;
        internal const int ErrSecNotTrusted = -67843;
        // "One or more certificates required to validate this certificate cannot be found": no path
        // to a trusted anchor (iOS 26 reports an unknown root this way, #239).
        internal const int ErrSecCreateChainFailed = -25318;

        /// <summary>
        /// Maps a bridge result to a verification result. Reads the path only for
        /// <see cref="ResultTrusted"/>; does not take ownership of <paramref name="pathBuffer"/>.
        /// </summary>
        internal static CertificateVerificationResult FromNative(
            int code, int osStatus, IntPtr pathBuffer, int pathBufferLength)
            => code == ResultTrusted
                ? CertificateVerificationResult.Trusted(ReadPath(pathBuffer, pathBufferLength))
                : Rejection(code, osStatus);

        /// <summary>
        /// The SecTrustEvaluateWithError error code to a result code, as <c>MapEvaluationError</c>
        /// in the bridge: validity period, no trusted anchor (not trusted, or no chain to an anchor),
        /// anything else (host name, usage, constraints, signatures, validity too long) invalid.
        /// Only codes that mean "no trusted anchor" become untrusted-root; every code rejects.
        /// </summary>
        internal static int MapEvaluationError(long errorCode)
        {
            switch (errorCode)
            {
                case ErrSecCertificateExpired:
                case ErrSecCertificateNotValidYet:
                    return ResultNotTimeValid;
                case ErrSecNotTrusted:
                case ErrSecCreateChainFailed:
                    return ResultUntrustedRoot;
                default:
                    return ResultInvalid;
            }
        }

        /// <summary>
        /// The rejection for a non-success result code. <see cref="ResultNotSet"/>, a stray
        /// <see cref="ResultTrusted"/> and unknown codes are bridge errors.
        /// </summary>
        internal static CertificateVerificationResult Rejection(int code, int osStatus)
        {
            switch (code)
            {
                case ResultUntrustedRoot:
                    return Fail(CertificateVerificationStatus.UntrustedRoot, "SecTrust: not trusted", osStatus);
                case ResultNotTimeValid:
                    return Fail(CertificateVerificationStatus.NotTimeValid, "SecTrust: outside the validity period", osStatus);
                case ResultInvalid:
                    return Fail(CertificateVerificationStatus.Invalid, "SecTrust: evaluation failed", osStatus);
                case ResultUnsupportedOs:
                    return Fail(CertificateVerificationStatus.NoVerifier, UnsupportedOsDetail, osStatus);
                case ResultNotSet:
                    return Fail(CertificateVerificationStatus.Invalid, "SecTrust bridge returned no result", osStatus);
                default:
                    return Fail(CertificateVerificationStatus.Invalid, "SecTrust bridge error " + code, osStatus);
            }
        }

        /// <summary>
        /// Copies the built path out of a bridge buffer. Throws <see cref="FormatException"/> on
        /// any inconsistency; the runner turns that into a rejection.
        /// </summary>
        internal static byte[][] ReadPath(IntPtr buffer, int length)
        {
            if (buffer == IntPtr.Zero || length < 4)
                throw new FormatException("SecTrust bridge returned no path");

            // The bridge copies up to 16 certificates (kTurboTrustMaxCertificates); the bound is applied
            // here, where MacSecTrustVerifier.ReadPath applies it while reading the chain (#1683). It only
            // rejects paths SecTrust already trusted, and never truncates one.
            int count = Marshal.ReadInt32(buffer, 0);
            if (count <= 0 || count > PlatformVerifierRunner.MaxPathLength)
                throw new FormatException("SecTrust bridge path count out of range");

            var path = new byte[count][];
            int offset = 4;
            for (int i = 0; i < count; i++)
            {
                if (length - offset < 4)
                    throw new FormatException("SecTrust bridge path truncated");
                int size = Marshal.ReadInt32(buffer, offset);
                offset += 4;
                if (size <= 0 || size > length - offset)
                    throw new FormatException("SecTrust bridge certificate length out of range");

                path[i] = new byte[size];
                Marshal.Copy(IntPtr.Add(buffer, offset), path[i], 0, size);
                offset += size;
            }

            if (offset != length)
                throw new FormatException("SecTrust bridge path has trailing bytes");

            return path;
        }

        private static CertificateVerificationResult Fail(
            CertificateVerificationStatus status, string detail, int osStatus)
            => CertificateVerificationResult.Rejected(status, detail + " (OSStatus " + osStatus + ")");
    }
}
