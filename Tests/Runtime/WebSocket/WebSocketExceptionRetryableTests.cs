using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1610: a rejected opening handshake and a proxy's non-2xx CONNECT reply are retryable by the same
    /// rule as <see cref="UHttpError.IsRetryable"/> for <see cref="UHttpErrorType.HttpError"/>: only the
    /// default retryable status set (500, 502, 503, 504; RFC 9110 section 15.6, #512). 501 and 505 do not
    /// change on a retry and 511 (RFC 6585 section 6) needs the user to authenticate to the network, so none
    /// of them is retryable. None of the 5xx statuses is a permanent connect failure either, so the
    /// resilient client still reconnects after one (with its backoff and attempt limit), as after 408/429.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketExceptionRetryableTests
    {
        private static readonly int[] Statuses =
        {
            300, 301, 302, 304, 307, 308, 400, 401, 403, 404, 405, 407, 408, 409, 410, 426, 429, 431,
            499, 500, 501, 502, 503, 504, 505, 506, 507, 508, 510, 511, 599,
        };

        [Test]
        public void HandshakeRejection_IsRetryable_AgreesWithUHttpError_ForEveryStatus()
        {
            foreach (int status in Statuses)
            {
                var ex = new WebSocketException(WebSocketError.HandshakeFailed, "rejected", null, status);

                Assert.AreEqual((HttpStatusCode)status, ex.HttpError.StatusCode, "status " + status);
                Assert.AreEqual(
                    UHttpError.IsDefaultRetryableStatus(status),
                    ex.IsRetryable(),
                    "handshake status " + status);
                if (ex.HttpError.Type == UHttpErrorType.HttpError)
                    Assert.AreEqual(ex.HttpError.IsRetryable(), ex.IsRetryable(), "handshake status " + status);
            }
        }

        [Test]
        public void ProxyConnectReply_IsRetryable_AgreesWithUHttpError_ForEveryStatus()
        {
            foreach (int status in Statuses)
            {
                var ex = WebSocketException.ForProxyReply(
                    WebSocketError.ProxyTunnelFailed, "refused", status, new HttpHeaders());

                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type, "status " + status);
                Assert.AreEqual(ex.HttpError.IsRetryable(), ex.IsRetryable(), "proxy status " + status);
                Assert.AreEqual(UHttpError.IsDefaultRetryableStatus(status), ex.IsRetryable(), "proxy status " + status);
            }
        }

        [TestCase(500, true)]
        [TestCase(501, false)]
        [TestCase(502, true)]
        [TestCase(503, true)]
        [TestCase(504, true)]
        [TestCase(505, false)]
        [TestCase(511, false)]
        public void HandshakeRejection_5xx_RetryableOnlyForDefaultSet_AndNeverPermanent(int status, bool retryable)
        {
            var ex = new WebSocketException(WebSocketError.HandshakeFailed, "rejected", null, status);

            Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
            Assert.AreEqual(retryable, ex.HttpError.IsRetryable());
            Assert.AreEqual(retryable, ex.IsRetryable());

            // The resilient client's reconnect loop stops only on a permanent failure
            // (ResilientWebSocketClient.IsPermanentConnectFailure); a 5xx is never one, so it reconnects.
            Assert.IsFalse(ex.IsPermanentConnectFailure());
            Assert.IsFalse(ResilientWebSocketClient.IsPermanentConnectFailure(ex));
        }

        [TestCase(501)]
        [TestCase(505)]
        [TestCase(511)]
        public void ProxyConnectReply_501_505_511_NotRetryable_AndNotPermanent(int status)
        {
            var ex = WebSocketException.ForProxyReply(
                WebSocketError.ProxyTunnelFailed, "refused", status, new HttpHeaders());

            Assert.IsFalse(ex.HttpError.IsRetryable());
            Assert.IsFalse(ex.IsRetryable());
            Assert.IsFalse(ResilientWebSocketClient.IsPermanentConnectFailure(ex));
        }
    }
}
