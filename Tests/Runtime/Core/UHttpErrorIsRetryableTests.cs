using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #512: <see cref="UHttpError.IsRetryable"/> classifies an <see cref="UHttpErrorType.HttpError"/> by the
    /// default retryable status set (500, 502, 503, 504) that the Retry module's policy also uses: 501, 505
    /// and 511 do not change on a retry (RFC 9110 section 15.6).
    /// </summary>
    [TestFixture]
    public class UHttpErrorIsRetryableTests
    {
        [TestCase(500, true)]
        [TestCase(502, true)]
        [TestCase(503, true)]
        [TestCase(504, true)]
        [TestCase(501, false)]
        [TestCase(505, false)]
        [TestCase(511, false)]
        [TestCase(599, false)]
        [TestCase(408, false)]
        [TestCase(429, false)]
        [TestCase(404, false)]
        [TestCase(302, false)]
        public void HttpError_FollowsTheDefaultRetryableStatusSet(int status, bool expected)
        {
            var error = new UHttpError(UHttpErrorType.HttpError, "status", null, (HttpStatusCode)status);

            Assert.AreEqual(expected, error.IsRetryable());
        }

        [Test]
        public void HttpError_WithoutStatus_IsNotRetryable()
        {
            Assert.IsFalse(new UHttpError(UHttpErrorType.HttpError, "no status").IsRetryable());
        }

        [Test]
        public void DefaultSet_Is500_502_503_504()
        {
            CollectionAssert.AreEqual(new[] { 500, 502, 503, 504 }, UHttpError.DefaultRetryableStatusCodes);
            for (int code = 100; code < 600; code++)
            {
                bool expected = code == 500 || code == 502 || code == 503 || code == 504;
                Assert.AreEqual(expected, UHttpError.IsDefaultRetryableStatus(code), "status " + code);
            }
        }
    }
}
