using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1351: <see cref="UHttpErrorType.TlsError"/> is appended, so the numeric values that applications
    /// may have stored do not change, and it is not retryable.
    /// </summary>
    [TestFixture]
    public sealed class TlsErrorTypeTests
    {
        [TestCase(UHttpErrorType.NetworkError, 0)]
        [TestCase(UHttpErrorType.Timeout, 1)]
        [TestCase(UHttpErrorType.HttpError, 2)]
        [TestCase(UHttpErrorType.CertificateError, 3)]
        [TestCase(UHttpErrorType.Cancelled, 4)]
        [TestCase(UHttpErrorType.InvalidRequest, 5)]
        [TestCase(UHttpErrorType.Unknown, 6)]
        [TestCase(UHttpErrorType.LimitExceeded, 7)]
        [TestCase(UHttpErrorType.TlsError, 8)]
        public void NumericValue_IsStable(UHttpErrorType type, int expected)
        {
            Assert.AreEqual(expected, (int)type);
        }

        [Test]
        public void TlsError_IsNotRetryable()
        {
            Assert.IsFalse(new UHttpError(UHttpErrorType.TlsError, "protocol_version(70)").IsRetryable());
        }

        [Test]
        public void ToString_NamesTheType()
        {
            StringAssert.StartsWith("[TlsError]", new UHttpError(UHttpErrorType.TlsError, "detail").ToString());
        }
    }
}
