using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1349: a wss:// connect reports a classified TLS failure as the HTTP transport does (RFC 8446
    /// section 6.2: negotiation alerts are not certificate alerts). Only the Certificate category is
    /// CertificateError; negotiation and platform failures are a statusless HandshakeFailed and a missing
    /// backend an InvalidRequest, each with the provider's message, none retryable, and the resilient client
    /// does not reconnect into any of them. A backend that cannot be resolved fails before any socket.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTlsFailureCategoryTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [TestCase(TlsFailureCategory.Certificate, WebSocketError.CertificateError, UHttpErrorType.CertificateError)]
        [TestCase(TlsFailureCategory.Negotiation, WebSocketError.HandshakeFailed, UHttpErrorType.InvalidRequest)]
        [TestCase(TlsFailureCategory.PlatformCapability, WebSocketError.HandshakeFailed, UHttpErrorType.InvalidRequest)]
        [TestCase(TlsFailureCategory.Configuration, WebSocketError.InvalidRequest, UHttpErrorType.InvalidRequest)]
        public void ProviderFailure_IsReportedByCategory_NeverRetried(
            TlsFailureCategory category, WebSocketError expected, UHttpErrorType expectedType)
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    string detail = "provider detail: " + category;
                    var provider = new ThrowingTlsProvider(new TlsHandshakeException(category, detail));
                    var options = CreateOptions();
                    options.TlsProvider = provider;

                    var error = await ConnectExpectingFailureAsync(
                        new Uri($"wss://127.0.0.1:{port}/tls"), options).ConfigureAwait(false);

                    Assert.AreEqual(1, provider.Handshakes, "The provider was not asked to handshake.");
                    Assert.AreEqual(expected, error.Error, error.ToString());
                    Assert.AreEqual(expectedType, error.HttpError.Type);
                    Assert.AreEqual(detail, error.Message);
                    Assert.IsNull(error.HandshakeStatusCode);
                    Assert.IsInstanceOf<AuthenticationException>(error.InnerException, error.ToString());
                    Assert.IsFalse(error.IsRetryable());
                    Assert.IsFalse(error.HttpError.IsRetryable());
                    Assert.IsTrue(ResilientWebSocketClient.IsPermanentConnectFailure(error),
                        "The resilient client would reconnect into a " + category + " TLS failure.");
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        [Test]
        public void MissingBouncyCastleBackend_IsInvalidRequest_BeforeAnySocket()
        {
            var registered = TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(null);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                AssertAsync.Run(async () =>
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    var options = CreateOptions();
                    options.TlsBackend = TlsBackend.BouncyCastle;

                    var error = await ConnectExpectingFailureAsync(
                        new Uri($"wss://127.0.0.1:{port}/tls"), options).ConfigureAwait(false);

                    Assert.AreEqual(WebSocketError.InvalidRequest, error.Error, error.ToString());
                    StringAssert.Contains(TlsProviderSelector.BouncyCastleDefine, error.Message);
                    Assert.IsTrue(ResilientWebSocketClient.IsPermanentConnectFailure(error));
                    Assert.IsFalse(listener.Pending(), "A TCP connection was opened for an unusable TLS backend.");
                });
            }
            finally
            {
                listener.Stop();
                TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(registered);
            }
        }

        [Test]
        public void StatuslessHandshakeFailure_WithoutATlsCause_StaysReconnectable()
        {
            // Only a TLS failure makes a statusless HandshakeFailed permanent: a handshake that got no
            // response (an I/O failure) is still worth another attempt.
            var dropped = new WebSocketException(WebSocketError.HandshakeFailed, "no response", new IOException("reset"));
            Assert.IsFalse(ResilientWebSocketClient.IsPermanentConnectFailure(dropped));
        }

        private static async Task<WebSocketException> ConnectExpectingFailureAsync(
            Uri uri, WebSocketConnectionOptions options)
        {
            using var transport = new RawSocketWebSocketTransport();
            var connection = new WebSocketConnection();
            try
            {
                using var guard = new CancellationTokenSource(Guard);
                Exception failure = null;
                try
                {
                    await connection.ConnectAsync(uri, transport, options, guard.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsNotNull(failure, "ConnectAsync succeeded.");
                Assert.IsFalse(guard.IsCancellationRequested, "The guard fired: " + failure);
                Assert.IsInstanceOf<WebSocketException>(failure, failure.ToString());
                return (WebSocketException)failure;
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = Guard,
                CloseHandshakeTimeout = TimeSpan.FromMilliseconds(500),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero
            };
        }

        /// <summary>Fails every handshake with the given classified failure, disposing the stream it got (#933).</summary>
        private sealed class ThrowingTlsProvider : ITlsProvider
        {
            private readonly TlsHandshakeException _failure;
            private int _handshakes;

            public ThrowingTlsProvider(TlsHandshakeException failure)
            {
                _failure = failure;
            }

            public int Handshakes => Volatile.Read(ref _handshakes);

            public string ProviderName => "Throwing";

            public bool IsAlpnSupported() => false;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
            {
                Interlocked.Increment(ref _handshakes);
                innerStream.Dispose();
                return Task.FromException<TlsResult>(_failure);
            }
        }
    }
}
