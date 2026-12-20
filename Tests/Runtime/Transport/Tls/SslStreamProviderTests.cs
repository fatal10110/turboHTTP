using System;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    [TestFixture]
    public class SslStreamProviderTests
    {
        [Test]
        public void ProviderName_ReturnsSslStream()
        {
            var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
            Assert.AreEqual("SslStream", provider.ProviderName);
        }

        [Test]
        public void IsAlpnSupported_ReturnsBoolean()
        {
            // The value depends on the platform and runtime; it must not throw and must not change
            // between calls, since connection setup reads it per handshake.
            var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
            var first = provider.IsAlpnSupported();
            Assert.AreEqual(first, provider.IsAlpnSupported());
            Assert.AreEqual(first, TlsProviderSelector.GetProvider(TlsBackend.SslStream).IsAlpnSupported());
        }

        [Test]
        public void Instance_ReturnsSameInstance()
        {
            var provider1 = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
            var provider2 = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
            Assert.AreSame(provider1, provider2, "SslStream provider should be a singleton");
        }

#if TURBOHTTP_INTEGRATION_TESTS
        [Test]
        [Category("Integration")]
        [Category("ExternalNetwork")]
        public void WrapAsync_ValidServer_Succeeds()
        {
            AssertValidServerHandshake();
        }

        // Shared by the tests that handshake with a real server (#891: a test never calls another test).
        private static void AssertValidServerHandshake()
        {
            string version = null;
            Task.Run(async () =>
            {
                var result = await WrapAsync("www.google.com", "www.google.com", new[] { "h2", "http/1.1" }, CancellationToken.None);

                Assert.IsNotNull(result.SecureStream);
                Assert.That(result.TlsVersion, Is.EqualTo("1.2").Or.EqualTo("1.3"));
                version = result.TlsVersion;
                Assert.AreEqual("SslStream", result.ProviderName);
            }).GetAwaiter().GetResult();

            // #607: the negotiated version per backend and runtime, for PlatformNotes.
            TestContext.WriteLine("TLS SslStream host=www.google.com version=" + version);
        }

        [Test]
        [Category("Integration")]
        [Category("ExternalNetwork")]
        public void WrapAsync_ExpiredCert_ThrowsAuthenticationException()
        {
            Task.Run(async () =>
            {
                try
                {
                    await WrapAsync("expired.badssl.com", "expired.badssl.com", Array.Empty<string>(), CancellationToken.None);
                    Assert.Fail("Expected AuthenticationException for expired certificate.");
                }
                catch (AuthenticationException)
                {
                    // Expected
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        [Category("Integration")]
        [Category("ExternalNetwork")]
        public void WrapAsync_WithAlpn_NegotiatesH2()
        {
            AssertAsync.Run(async () =>
            {
                var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
                var result = await WrapAsync("www.google.com", "www.google.com", new[] { "h2", "http/1.1" }, CancellationToken.None);

                Assert.IsNotNull(result.SecureStream);
                Assert.AreEqual("SslStream", result.ProviderName);
                // #413: strict where the runtime can negotiate ALPN, a skip naming the reason where it cannot.
                AlpnAssert.NegotiatedH2(provider, result.NegotiatedAlpn, "www.google.com");
            });
        }

        [Test]
        [Category("Integration")]
        [Category("ExternalNetwork")]
        public void WrapAsync_WithAlpn_NegotiatesHttp11()        {
            Task.Run(async () =>
            {
                var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
                var result = await WrapAsync("example.com", "example.com", new[] { "http/1.1" }, CancellationToken.None);

                Assert.IsNotNull(result.SecureStream);
                Assert.AreEqual("SslStream", result.ProviderName);
                if (provider.IsAlpnSupported())
                {
                    Assert.That(result.NegotiatedAlpn, Is.EqualTo("http/1.1").Or.Null);
                }
            }).GetAwaiter().GetResult();
        }

        [Test]
        [Category("Integration")]
        [Category("ExternalNetwork")]
        public void WrapAsync_RealServer_SucceedsWithTls12OrHigher()
        {
            AssertValidServerHandshake();
        }

        [Test]
        [Category("Integration")]
        [Category("ExternalNetwork")]
        public void WrapAsync_CancellationRequested_ThrowsOperationCanceledException()        {
            Task.Run(async () =>
            {
                using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);

                socket.Connect("www.google.com", 443);
                using var stream = new NetworkStream(socket, true);

                using var cts = new CancellationTokenSource();
                cts.Cancel();

                var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);

                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                    await provider.WrapAsync(stream, "www.google.com", new[] { "h2" }, cts.Token));
            }).GetAwaiter().GetResult();
        }

        private static async Task<TlsResult> WrapAsync(
            string tcpHost,
            string tlsHost,
            string[] alpn,
            CancellationToken ct)
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                ConnectWithTimeout(socket, tcpHost, 443, 8000);
            }
            catch (TimeoutException)
            {
                TestRequirements.IgnoreEnvironment($"TCP connect to {tcpHost}:443 timed out in this environment.");
                throw;
            }
            catch (SocketException ex)
            {
                TestRequirements.IgnoreEnvironment($"TCP connect to {tcpHost}:443 failed ({ex.SocketErrorCode}) in this environment.");
                throw;
            }

            using var stream = new NetworkStream(socket, true);

            var provider = TlsProviderSelector.GetProvider(TlsBackend.SslStream);
            var wrapTask = Task.Run(async () => await provider.WrapAsync(stream, tlsHost, alpn, ct));
            var completed = await Task.WhenAny(wrapTask, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None));
            if (completed != wrapTask)
            {
                TestRequirements.IgnoreEnvironment($"SslStream TLS handshake to {tlsHost} exceeded hard timeout in this environment.");
                throw new TimeoutException();
            }

            return await wrapTask;
        }

        private static void ConnectWithTimeout(Socket socket, string host, int port, int timeoutMs)
        {
            var ar = socket.BeginConnect(host, port, null, null);
            try
            {
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    throw new TimeoutException($"Connect to {host}:{port} timed out after {timeoutMs}ms.");

                socket.EndConnect(ar);
            }
            finally
            {
                ar.AsyncWaitHandle.Close();
            }
        }
#endif
    }
}
