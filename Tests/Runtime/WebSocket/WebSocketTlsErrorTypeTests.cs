using System.IO;
using System.Security.Authentication;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1351: only a statusless <see cref="WebSocketError.HandshakeFailed"/> with a TLS cause is a
    /// <see cref="UHttpErrorType.TlsError"/>; a certificate failure and an opening handshake that failed
    /// for another reason keep their type. The connect through the built-in transport is covered by
    /// <see cref="WebSocketTlsFailureCategoryTests"/>.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTlsErrorTypeTests
    {
        [Test]
        public void HandshakeFailed_WithATlsCause_IsTlsError()
        {
            var error = new WebSocketException(
                WebSocketError.HandshakeFailed, "protocol_version(70)", new AuthenticationException("tls"));

            Assert.AreEqual(UHttpErrorType.TlsError, error.HttpError.Type);
            Assert.IsFalse(error.IsRetryable());
            Assert.IsFalse(error.HttpError.IsRetryable());
        }

        [Test]
        public void HandshakeFailed_WithoutATlsCause_StaysInvalidRequest()
        {
            Assert.AreEqual(
                UHttpErrorType.InvalidRequest,
                new WebSocketException(WebSocketError.HandshakeFailed, "bad accept key").HttpError.Type);
            Assert.AreEqual(
                UHttpErrorType.InvalidRequest,
                new WebSocketException(WebSocketError.HandshakeFailed, "reset", new IOException("reset")).HttpError.Type);
        }

        [TestCase(302, UHttpErrorType.InvalidRequest)]
        [TestCase(403, UHttpErrorType.HttpError)]
        [TestCase(503, UHttpErrorType.HttpError)]
        public void HandshakeFailed_WithAStatus_FollowsTheStatus(int status, UHttpErrorType expected)
        {
            var error = new WebSocketException(
                WebSocketError.HandshakeFailed, "rejected", new AuthenticationException("x"), status);

            Assert.AreEqual(expected, error.HttpError.Type);
        }

        // A custom IWebSocketTransport may report the HTTP transport's error: not a retryable ConnectionClosed.
        [Test]
        public void TransportTlsError_IsAPermanentHandshakeFailure()
        {
            var failure = new UHttpException(new UHttpError(UHttpErrorType.TlsError, "handshake_failure(40)"));

            var error = WebSocketConnection.MapConnectFailure(failure);

            Assert.AreEqual(WebSocketError.HandshakeFailed, error.Error);
            Assert.AreEqual(UHttpErrorType.TlsError, error.HttpError.Type);
            Assert.AreSame(failure, error.InnerException);
            Assert.AreEqual(failure.Message, error.Message);
            Assert.IsFalse(error.IsRetryable());
            Assert.IsTrue(ResilientWebSocketClient.IsPermanentConnectFailure(error));
        }

        [Test]
        public void TransportCertificateFailure_StaysCertificateError()
        {
            var raw = WebSocketConnection.MapConnectFailure(new AuthenticationException("rejected"));
            var mapped = WebSocketConnection.MapConnectFailure(
                new UHttpException(new UHttpError(UHttpErrorType.CertificateError, "rejected")));

            Assert.AreEqual(UHttpErrorType.CertificateError, raw.HttpError.Type);
            Assert.AreEqual(UHttpErrorType.CertificateError, mapped.HttpError.Type);
        }
    }
}
