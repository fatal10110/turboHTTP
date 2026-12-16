using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #813: user:password@ in HTTPS_PROXY authenticates the CONNECT against a 407 Basic challenge when
    /// AllowPlaintextProxyAuth is on (the #552 resolver moves it into the proxy credentials), and the
    /// credentials appear neither in the request line nor in the failure.
    /// </summary>
    public partial class RawSocketTransportProxy407Tests
    {
        private static readonly string[] ProxyEnvNames =
            { "http_proxy", "HTTP_PROXY", "https_proxy", "HTTPS_PROXY", "no_proxy", "NO_PROXY" };

        [Test]
        public void Connect407_EnvironmentProxyUserInfo_AnswersChallengeWithBasic()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ScriptedProxy(request =>
                {
                    if (request.ProxyAuthorization == null)
                    {
                        return new ProxyReply(
                            "HTTP/1.1 407 Proxy Authentication Required\r\n" + BasicChallenge +
                            "Content-Length: 0\r\nConnection: keep-alive\r\n\r\n",
                            close: false);
                    }

                    return new ProxyReply("HTTP/1.1 200 Connection Established\r\n\r\n", close: true);
                });

                var saved = new string[ProxyEnvNames.Length];
                for (var i = 0; i < ProxyEnvNames.Length; i++)
                    saved[i] = Environment.GetEnvironmentVariable(ProxyEnvNames[i]);
                try
                {
                    // Windows environment names are case-insensitive: clear every spelling first.
                    foreach (var name in ProxyEnvNames)
                        Environment.SetEnvironmentVariable(name, null);
                    Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://user:pass@127.0.0.1:" + proxy.Port);

                    using var client = new UHttpClient(new UHttpClientOptions
                    {
                        AllowCleartext = true,
                        Transport = new RawSocketTransport(tlsBackend: TlsBackend.SslStream),
                        DisposeTransport = true,
                        Proxy = new ProxySettings { AllowPlaintextProxyAuth = true }
                    });

                    var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                        await client.Get("https://origin.example.com/secure").SendBufferedAsync());

                    // The tunnel opened (the 407 was answered); the failure is the TLS handshake on the
                    // closed tunnel, never a proxy-authentication error, and it carries no credentials.
                    Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type, ex.ToString());
                    StringAssert.DoesNotContain("user:pass", ex.ToString());
                    StringAssert.DoesNotContain("dXNlcjpwYXNz", ex.ToString());
                }
                finally
                {
                    foreach (var name in ProxyEnvNames)
                        Environment.SetEnvironmentVariable(name, null);
                    for (var i = 0; i < ProxyEnvNames.Length; i++)
                    {
                        if (saved[i] != null)
                            Environment.SetEnvironmentVariable(ProxyEnvNames[i], saved[i]);
                    }
                }

                var requests = proxy.Requests;
                Assert.GreaterOrEqual(requests.Count, 2);
                Assert.AreEqual("CONNECT origin.example.com:443 HTTP/1.1", requests[0].RequestLine);
                Assert.IsNull(requests[0].ProxyAuthorization, "Basic is sent only in answer to the challenge");
                Assert.AreEqual("CONNECT origin.example.com:443 HTTP/1.1", requests[1].RequestLine);
                Assert.AreEqual(ExpectedBasic, requests[1].ProxyAuthorization);
            });
        }
    }
}
