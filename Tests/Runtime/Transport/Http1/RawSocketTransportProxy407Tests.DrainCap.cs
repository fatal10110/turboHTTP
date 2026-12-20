using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Proxy;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #622: one proxy challenge drain cap. A CONNECT 407 whose body is larger than
    /// <see cref="ProxyConnector.MaxProxyChallengeDrainBytes"/> (the forward-proxy cap) is not
    /// drained: the authenticated CONNECT goes on a new connection, as for an undrainable
    /// forward-proxy 407.
    /// </summary>
    public partial class RawSocketTransportProxy407Tests
    {
        [Test]
        public void Connect407_BodyOverDrainCap_RetriesOnFreshConnection()
        {
            AssertAsync.Run(async () =>
            {
                var body = new string('x', ConnectReplyReader.MaxDrainBytes + 1);
                using var proxy = new ScriptedProxy(request =>
                {
                    if (request.ProxyAuthorization == null)
                    {
                        return new ProxyReply(
                            "HTTP/1.1 407 Proxy Authentication Required\r\n" + BasicChallenge +
                            "Content-Length: " + body.Length + "\r\nConnection: keep-alive\r\n\r\n" + body,
                            close: false);
                    }

                    return new ProxyReply("HTTP/1.1 200 Connection Established\r\n\r\n", close: true);
                });

                using var client = CreateClient(proxy.Port, allowPlaintextProxyAuth: true, sslStreamOnly: true);

                var ex = AssertAsync.ThrowsAsync<UHttpException>(async () =>
                    await client.Get("https://origin.example.com/secure").SendBufferedAsync());

                // The tunnel opened (the 407 was answered); the failure is the TLS handshake on the
                // closed tunnel.
                Assert.AreEqual(UHttpErrorType.NetworkError, ex.HttpError.Type, ex.ToString());
                var requests = proxy.Requests;
                Assert.GreaterOrEqual(requests.Count, 2);
                Assert.IsNull(requests[0].ProxyAuthorization);
                Assert.AreEqual(2, requests[1].Connection, "a 407 body over the drain cap is not drained");
                Assert.AreEqual(1, requests[1].IndexOnConnection);
                Assert.AreEqual(ExpectedBasic, requests[1].ProxyAuthorization);
            });
        }
    }
}
