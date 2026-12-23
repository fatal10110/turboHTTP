using System.Net;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Proxy;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// #829: once a forward-proxy Basic challenge was answered successfully, later forwarded requests
    /// to the same proxy and credential send Proxy-Authorization preemptively (RFC 7617 section 2.2),
    /// so a non-replayable body goes through; a 407 to such a request drops the record.
    /// </summary>
    public partial class RawSocketTransportProxy407Tests
    {
        private const string KeepAlive407 =
            "HTTP/1.1 407 Proxy Authentication Required\r\n" + BasicChallenge + "Content-Length: 0\r\n\r\n";

        [Test]
        public void ForwardProxy_AfterAnsweredChallenge_SendsBasicPreemptively()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ScriptedProxy(request => request.ProxyAuthorization == null
                    ? new ProxyReply(KeepAlive407, close: false)
                    : new ProxyReply("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", close: false));

                using var client = CreateClient(proxy.Port, allowPlaintextProxyAuth: true);
                using (var first = await client.Get("http://origin.example.com/one").SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
                using (var second = await client.Get("http://other.example.com/two").SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

                var requests = proxy.Requests;
                Assert.AreEqual(3, requests.Count, "the second request is sent once, with credentials");
                Assert.IsNull(requests[0].ProxyAuthorization);
                Assert.AreEqual(ExpectedBasic, requests[1].ProxyAuthorization);
                Assert.AreEqual("GET http://other.example.com/two HTTP/1.1", requests[2].RequestLine);
                Assert.AreEqual(ExpectedBasic, requests[2].ProxyAuthorization);
            });
        }

        [Test]
        public void ForwardProxy_NonReplayableBody_SucceedsAfterChallengeWasAnswered()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ScriptedProxy(request => request.ProxyAuthorization == null
                    ? new ProxyReply(KeepAlive407, close: false)
                    : new ProxyReply("HTTP/1.1 201 Created\r\nContent-Length: 0\r\n\r\n", close: false));

                using var client = CreateClient(proxy.Port, allowPlaintextProxyAuth: true);
                using (var first = await client.Get("http://origin.example.com/warmup").SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);

                using var body = new NonSeekableStream(Encoding.UTF8.GetBytes("payload"));
                using var response = await client
                    .Post("http://origin.example.com/upload")
                    .WithStreamBody(body, 7, leaveOpen: true)
                    .SendBufferedAsync();

                Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
                var requests = proxy.Requests;
                Assert.AreEqual(3, requests.Count);
                Assert.AreEqual(ExpectedBasic, requests[2].ProxyAuthorization);
                Assert.AreEqual("payload", Encoding.UTF8.GetString(requests[2].Body));
            });
        }

        [Test]
        public void ForwardProxy_PreemptiveBasicAnsweredWith407_DropsTheRecord()
        {
            AssertAsync.Run(async () =>
            {
                // The credential is accepted once (request 2), then rejected: request 3 is the
                // preemptive one, and request 4 starts without credentials again.
                var seen = 0;
                using var proxy = new ScriptedProxy(request =>
                {
                    var index = Interlocked.Increment(ref seen);
                    return request.ProxyAuthorization != null && index == 2
                        ? new ProxyReply("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", close: false)
                        : new ProxyReply(KeepAlive407, close: false);
                });

                using var client = CreateClient(proxy.Port, allowPlaintextProxyAuth: true);
                using (var first = await client.Get("http://origin.example.com/one").SendBufferedAsync())
                    Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
                using (var second = await client.Get("http://origin.example.com/two").SendBufferedAsync())
                    Assert.AreEqual((HttpStatusCode)407, second.StatusCode);
                using (var third = await client.Get("http://origin.example.com/three").SendBufferedAsync())
                    Assert.AreEqual((HttpStatusCode)407, third.StatusCode);

                var requests = proxy.Requests;
                Assert.AreEqual(5, requests.Count);
                Assert.AreEqual(ExpectedBasic, requests[2].ProxyAuthorization, "preemptive");
                Assert.IsNull(requests[3].ProxyAuthorization, "the record was dropped by the 407");
                Assert.AreEqual(ExpectedBasic, requests[4].ProxyAuthorization, "the challenge is answered again");
            });
        }

        [Test]
        public void ForwardProxy_WithoutPlaintextOptIn_NeverSendsBasic()
        {
            AssertAsync.Run(async () =>
            {
                using var proxy = new ScriptedProxy(_ => new ProxyReply(KeepAlive407, close: false));

                using var client = CreateClient(proxy.Port, allowPlaintextProxyAuth: false);
                for (var i = 0; i < 2; i++)
                {
                    using var response = await client.Get("http://origin.example.com/r").SendBufferedAsync();
                    Assert.AreEqual((HttpStatusCode)407, response.StatusCode);
                }

                var requests = proxy.Requests;
                Assert.AreEqual(2, requests.Count);
                Assert.IsNull(requests[0].ProxyAuthorization);
                Assert.IsNull(requests[1].ProxyAuthorization);
            });
        }

        [Test]
        public void ForwardProxyAuthKey_SeparatesEndpointsAndCredentials_WithoutSecrets()
        {
            var alice = new ProxySettings { Credentials = new NetworkCredential("alice", "s3cret-a") };
            var aliceAgain = new ProxySettings { Credentials = new NetworkCredential("alice", "s3cret-a") };
            var bob = new ProxySettings { Credentials = new NetworkCredential("bob", "s3cret-b") };

            var key = AuthKey("proxy.test", 3128, alice);

            Assert.AreEqual(key, AuthKey("proxy.test", 3128, aliceAgain));
            Assert.AreNotEqual(key, AuthKey("proxy.test", 3128, bob));
            Assert.AreNotEqual(key, AuthKey("proxy.test", 8080, alice));
            Assert.AreNotEqual(key, AuthKey("other.test", 3128, alice));
            Assert.AreNotEqual(key, AuthKey("proxy.test", 3128, new ProxySettings()));
            StringAssert.DoesNotContain("alice", key);
            StringAssert.DoesNotContain("s3cret", key);
        }

        private static string AuthKey(string proxyHost, int proxyPort, ProxySettings proxy) =>
            ProxyConnector.BuildForwardProxyAuthKey(ProxyConnector.BuildTunnelProxyKeyHost(proxyHost, proxy), proxyPort);
    }
}
