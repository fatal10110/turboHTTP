using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #1351: the transport reports a classified handshake failure that is not about a certificate as
    /// <see cref="UHttpErrorType.TlsError"/> (RFC 8446 section 6.2), and no certificate failure moves to it.
    /// </summary>
    [TestFixture]
    public sealed class TlsErrorTypeMappingTests
    {
        [Test]
        public void EveryCategory_HasItsErrorType_AndNoneIsRetryable()
        {
            foreach (TlsFailureCategory category in Enum.GetValues(typeof(TlsFailureCategory)))
            {
                var type = RawSocketTransport.MapTlsFailure(category);

                Assert.AreEqual(ExpectedType(category), type, category.ToString());
                Assert.IsFalse(new UHttpError(type, "x").IsRetryable(), category.ToString());
            }
        }

        private static UHttpErrorType ExpectedType(TlsFailureCategory category)
        {
            switch (category)
            {
                case TlsFailureCategory.Certificate:
                    return UHttpErrorType.CertificateError;
                case TlsFailureCategory.Negotiation:
                case TlsFailureCategory.PlatformCapability:
                    return UHttpErrorType.TlsError;
                case TlsFailureCategory.Configuration:
                    return UHttpErrorType.InvalidRequest;
                default:
                    throw new AssertionException("Decide the error type of the new category " + category + ".");
            }
        }
    }
}
