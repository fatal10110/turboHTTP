using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.Proxy
{
    /// <summary>
    /// #622: a WebSocket proxy tunnel that fails on the proxy's non-2xx CONNECT reply (RFC 9110
    /// section 9.3.6) keeps the proxy status and a redacted copy of the reply headers in its
    /// <see cref="UHttpError"/>, as the HTTP transport does (#670), with the same classification:
    /// a 4xx is not retryable, and of the 5xx statuses only the default retryable set (500, 502, 503, 504;
    /// RFC 9110 section 15.6, #512, #1610) is. 501, 505 and 511 are neither retryable nor permanent.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketProxyConnectStatusTests
    {
        private static readonly Uri Target = new Uri("ws://echo.example.com/socket");

        [TestCase(302, false, false)]
        [TestCase(403, false, true)]
        [TestCase(429, false, false)]
        [TestCase(500, true, false)]
        [TestCase(501, false, false)]
        [TestCase(502, true, false)]
        [TestCase(503, true, false)]
        [TestCase(504, true, false)]
        [TestCase(505, false, false)]
        [TestCase(511, false, false)]
        public void NonSuccessConnectReply_KeepsStatusAndHeaders_WithHttpClassification(
            int status, bool retryable, bool permanent)
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new OneReplyProxy(
                    "HTTP/1.1 " + status + " Refused\r\n" +
                    "X-Proxy-Reason: policy\r\n" +
                    "Set-Cookie: proxy-session=secret\r\n" +
                    "Retry-After: 7\r\n" +
                    "Content-Length: 0\r\n\r\n");

                var ex = await ConnectExpectingFailureAsync(proxy.Port, withCredentials: false);

                Assert.AreEqual(WebSocketError.ProxyTunnelFailed, ex.Error);
                Assert.AreEqual((HttpStatusCode)status, ex.HttpError.StatusCode);
                Assert.AreEqual(UHttpErrorType.HttpError, ex.HttpError.Type);
                Assert.IsNull(ex.HandshakeStatusCode, "The origin handshake never ran.");

                var headers = ex.HttpError.ResponseHeaders;
                Assert.IsNotNull(headers);
                Assert.AreEqual("policy", headers.Get("X-Proxy-Reason"));
                Assert.AreEqual("7", headers.Get("Retry-After"));
                Assert.AreEqual("[REDACTED]", headers.Get("Set-Cookie"));

                // The HTTP transport's rule (UHttpError.IsRetryable for HttpError) and the WebSocket one agree.
                Assert.AreEqual(retryable, ex.HttpError.IsRetryable());
                Assert.AreEqual(retryable, ex.IsRetryable());
                Assert.AreEqual(permanent, ex.IsPermanentConnectFailure());
                StringAssert.DoesNotContain("secret", ex.ToString());
            });
        }

        [Test]
        public void ProxyAuthRequiredWithoutCredentials_KeepsStatusAndRedactedChallenge()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new OneReplyProxy(
                    "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                    "Proxy-Authenticate: Basic realm=\"corp\"\r\n" +
                    "Content-Length: 0\r\n\r\n");

                var ex = await ConnectExpectingFailureAsync(proxy.Port, withCredentials: false);

                Assert.AreEqual(WebSocketError.ProxyAuthenticationRequired, ex.Error);
                Assert.AreEqual((HttpStatusCode)407, ex.HttpError.StatusCode);
                Assert.AreEqual(UHttpErrorType.InvalidRequest, ex.HttpError.Type);
                Assert.AreEqual("[REDACTED]", ex.HttpError.ResponseHeaders.Get("Proxy-Authenticate"));
                Assert.IsFalse(ex.IsRetryable());
                Assert.IsTrue(ex.IsPermanentConnectFailure());
            });
        }

        [Test]
        public void ProxyRejectsBasicCredentials_IsNotRetryable()
        {
            AssertAsync.Run(async () =>
            {
                // Two 407s on one keep-alive connection: the first draws the Basic retry, the second
                // rejects it.
                const string challenge =
                    "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                    "Proxy-Authenticate: Basic realm=\"corp\"\r\n" +
                    "Content-Length: 0\r\n\r\n";
                using var proxy = new OneReplyProxy(challenge, challenge);

                var ex = await ConnectExpectingFailureAsync(proxy.Port, withCredentials: true);

                Assert.AreEqual(WebSocketError.ProxyTunnelFailed, ex.Error);
                Assert.AreEqual((HttpStatusCode)407, ex.HttpError.StatusCode);
                Assert.IsNotNull(ex.HttpError.ResponseHeaders);
                Assert.IsFalse(ex.IsRetryable());
                Assert.IsTrue(ex.IsPermanentConnectFailure());
            });
        }

        private static async Task<WebSocketException> ConnectExpectingFailureAsync(int proxyPort, bool withCredentials)
        {
            var proxyUri = new Uri("http://127.0.0.1:" + proxyPort);
            var options = new WebSocketConnectionOptions
            {
                AllowCleartext = true,
                ProxySettings = withCredentials
                    ? new WebSocketProxySettings(proxyUri, new ProxyCredentials("user", "pass"))
                    : new WebSocketProxySettings(proxyUri)
            };

            using var transport = new RawSocketWebSocketTransport();
            try
            {
                var stream = await transport.ConnectAsync(Target, options, CancellationToken.None);
                stream.Dispose();
            }
            catch (WebSocketException ex)
            {
                return ex;
            }

            Assert.Fail("ConnectAsync succeeded");
            return null;
        }

        /// <summary>
        /// Loopback http:// proxy for one connection: for each CONNECT head it reads it writes the next
        /// scripted reply; after the last one it keeps the connection open until disposed.
        /// </summary>
        private sealed class OneReplyProxy : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly string[] _replies;
            private TcpClient _client;

            public OneReplyProxy(params string[] replies)
            {
                _replies = replies;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(ServeAsync);
            }

            public int Port { get; }

            public void Dispose()
            {
                try { _listener.Stop(); } catch { }
                try { Volatile.Read(ref _client)?.Close(); } catch { }
            }

            private async Task ServeAsync()
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    Volatile.Write(ref _client, client);
                    var stream = client.GetStream();
                    foreach (var reply in _replies)
                    {
                        if (!await ReadHeadAsync(stream))
                            return;

                        var bytes = Encoding.ASCII.GetBytes(reply);
                        await stream.WriteAsync(bytes, 0, bytes.Length);
                        await stream.FlushAsync();
                    }
                }
                catch (Exception)
                {
                    // The client went away; the test asserts what it saw.
                }
            }

            private static async Task<bool> ReadHeadAsync(Stream stream)
            {
                var one = new byte[1];
                int matched = 0;
                for (int total = 0; total < 16 * 1024; total++)
                {
                    if (await stream.ReadAsync(one, 0, 1) <= 0)
                        return false;

                    char c = (char)one[0];
                    matched = (matched % 2 == 0 && c == '\r') || (matched % 2 == 1 && c == '\n') ? matched + 1 : (c == '\r' ? 1 : 0);
                    if (matched == 4)
                        return true;
                }

                return false;
            }
        }
    }
}
