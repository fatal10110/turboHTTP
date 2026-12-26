using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.MobileCleartext
{
    /// <summary>
    /// #1917: the build of the mobile-cleartext run refuses cleartext unless the caller opts in, as an iOS or Android
    /// player does. Compiled only into that run (run.sh --mobile-cleartext): without these tests, a run against the
    /// normal DLLs would pass and prove nothing.
    /// </summary>
    [TestFixture]
    public sealed class MobileCleartextDefaultTests
    {
        [Test]
        public void EveryOption_DefaultsToRefused()
        {
            Assert.IsFalse(CleartextTrafficPolicy.DefaultAllowCleartext);
            Assert.IsFalse(new UHttpClientOptions().AllowCleartext);
            Assert.IsFalse(new WebSocketConnectionOptions().AllowCleartext);
        }

        [Test]
        public void HttpRequestWithoutTheOptIn_FailsBeforeAnySocket()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/";
                using var client = new UHttpClient(
                    new UHttpClientOptions { Transport = new RawSocketTransport(), DisposeTransport = true });

                var error = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await client.Get(url).SendBufferedAsync());

                Assert.AreEqual(UHttpErrorType.InvalidRequest, error.HttpError.Type, error.ToString());
                StringAssert.Contains("AllowCleartext", error.HttpError.Message);
                Assert.IsFalse(listener.Pending(), "no connection may be opened");
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
