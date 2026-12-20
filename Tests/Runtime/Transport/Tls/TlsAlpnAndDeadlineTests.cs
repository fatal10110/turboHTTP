using System;
using System.Diagnostics;
using System.IO;
using System.Net.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Proxy;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #917: a server-selected ALPN protocol the client did not offer fails the handshake
    /// (RFC 7301 section 3.2). #925: the SslStream handshake has the BouncyCastle provider's
    /// deadline, also inside a CONNECT tunnel. #927: SslStream offers ALPN names other than h2 and
    /// http/1.1 instead of dropping them.
    /// </summary>
    [TestFixture]
    public class TlsAlpnAndDeadlineTests
    {
        private const short IllegalParameter = 47;
        private static readonly string[] Http11Only = { "http/1.1" };

        // ---- #917, BouncyCastle --------------------------------------------------------------

        [Test]
        public void BouncyCastle_ServerSelectsUnofferedProtocol_FailsWithIllegalParameter()
        {
            var provider = ClientHelloCapture.CreateBouncyCastleProvider(5000);
            byte[] clientAlert = null;
            using var alertRead = new ManualResetEventSlim(false);
            using var server = BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                try
                {
                    ClientHelloCapture.ReadHandshakeMessage(stream);
                    WriteServerHello(stream, "h2"); // the client offered only http/1.1
                    var alert = new byte[7];
                    BouncyCastleLoopbackServer.ReadExact(stream, alert, alert.Length);
                    clientAlert = alert;
                }
                finally
                {
                    alertRead.Set();
                }

                BouncyCastleLoopbackServer.DrainUntilClosed(stream);
            });

            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(
                async () => await HandshakeAsync(provider, server.Port, Http11Only));

            Assert.AreEqual(TlsFailureCategory.Negotiation, ex.Category, ex.ToString());
            StringAssert.Contains("illegal_parameter", ex.Message);
            StringAssert.Contains("did not offer", ex.Message);
            StringAssert.Contains("'h2'", ex.Message);

            Assert.IsTrue(alertRead.Wait(TimeSpan.FromSeconds(10)), "The scripted server never finished reading.");
            Assert.IsNull(server.HandlerError, "Scripted server failed: " + server.HandlerError);
            Assert.IsNotNull(clientAlert, "The client sent no alert.");
            Assert.AreEqual(ClientHelloCapture.AlertRecord, clientAlert[0], "Expected an alert record.");
            Assert.AreEqual(2, clientAlert[5], "Expected a fatal alert.");
            Assert.AreEqual(IllegalParameter, clientAlert[6], "Expected illegal_parameter (RFC 7301 section 3.2).");
        }

        [Test]
        public void BouncyCastle_ServerSelectsOfferedProtocol_HandshakeContinues()
        {
            // The handshake passes the ServerHello and fails only on the server's own alert: the
            // membership check accepts a protocol the client offered.
            var provider = ClientHelloCapture.CreateBouncyCastleProvider(5000);
            using var server = BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                ClientHelloCapture.ReadHandshakeMessage(stream);
                WriteServerHello(stream, "http/1.1");
                ClientHelloCapture.WriteHandshakeFailureAlert(stream);
                BouncyCastleLoopbackServer.DrainUntilClosed(stream);
            });

            var ex = AssertAsync.ThrowsAsync<TlsHandshakeException>(
                async () => await HandshakeAsync(provider, server.Port, new[] { "h2", "http/1.1" }));

            StringAssert.Contains(
                "handshake_failure(40) received from", ex.Message, "The client must not reject an offered protocol.");
            Assert.IsNull(server.HandlerError, "Scripted server failed: " + server.HandlerError);
        }

        // ---- #917, SslStream -----------------------------------------------------------------

        [Test]
        public void SslStream_EnsureOfferedProtocol_RejectsUnofferedSelection()
        {
            SslStreamTlsProvider.EnsureOfferedProtocol(null, Http11Only);
            SslStreamTlsProvider.EnsureOfferedProtocol("http/1.1", Http11Only);
            SslStreamTlsProvider.EnsureOfferedProtocol("h2", new[] { "h2", "http/1.1" });

            var ex = Assert.Throws<TlsHandshakeException>(
                () => SslStreamTlsProvider.EnsureOfferedProtocol("h2", Http11Only));
            Assert.AreEqual(TlsFailureCategory.Negotiation, ex.Category);
            StringAssert.Contains("did not offer", ex.Message);
        }

        // ---- #925 ----------------------------------------------------------------------------

        [Test]
        public void SslStream_ServerThatNeverAnswers_FailsAtTheHandshakeBound()
        {
            const int timeoutMillis = 500;
            var provider = new SslStreamTlsProvider(timeoutMillis);
            using var server = BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                ClientHelloCapture.ReadHandshakeMessage(stream);
                BouncyCastleLoopbackServer.DrainUntilClosed(stream); // never answers
            });

            var stopwatch = Stopwatch.StartNew();
            var ex = AssertAsync.ThrowsAsync<IOException>(
                async () => await HandshakeAsync(provider, server.Port, Http11Only));
            stopwatch.Stop();

            Assert.IsInstanceOf<TimeoutException>(ex.InnerException, ex.ToString());
            StringAssert.Contains("timed out after 500 ms", ex.Message);
            Assert.Less(stopwatch.ElapsedMilliseconds, 15000,
                "The handshake must fail at its bound, not at the 30 s caller timeout.");
        }

        [Test]
        public void SslStream_HandshakeIgnoringItsToken_IsAbandonedAndDisposedAtTheBound()
        {
            // A runtime whose handshake never completes and ignores the token: the deadline still
            // ends the call, disposes the SslStream (which disposes its inner stream) and then the
            // inner stream itself (ITlsProvider ownership rule).
            var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SslStream handshakeStream = null;
            var provider = new SslStreamTlsProvider(
                simulateNoAlpn: false,
                handshakeOverride: (ssl, _) =>
                {
                    handshakeStream = ssl;
                    return never.Task;
                },
                handshakeTimeoutMillis: 200);
            var inner = new DisposeCountingStream();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var ex = AssertAsync.ThrowsAsync<IOException>(
                async () => await provider.WrapAsync(inner, "localhost", Http11Only, cts.Token));

            Assert.IsInstanceOf<TimeoutException>(ex.InnerException, ex.ToString());
            Assert.IsNotNull(handshakeStream, "The handshake never started.");
            Assert.GreaterOrEqual(inner.Disposals, 2,
                "Both the SslStream (leaveInnerStreamOpen: false) and the provider must dispose the inner stream.");
            Assert.IsFalse(cts.IsCancellationRequested, "The caller token must not be what ended the handshake.");
            never.TrySetResult(true);
        }

        [Test]
        public void SslStream_CallerCancelBeforeDeadline_StaysOperationCanceled()
        {
            // The caller cancels while the handshake is pending; the deadline is far away.
            var never = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cts = new CancellationTokenSource();
            var provider = new SslStreamTlsProvider(
                simulateNoAlpn: false,
                handshakeOverride: (ssl, _) =>
                {
                    cts.Cancel();
                    return never.Task;
                },
                handshakeTimeoutMillis: 30000);

            var ex = AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(
                async () => await provider.WrapAsync(new DisposeCountingStream(), "localhost", Http11Only, cts.Token));

            Assert.AreEqual(cts.Token, ex.CancellationToken);
            never.TrySetResult(true);
        }

        [Test]
        public void SslStream_ConnectTunnelThatNeverAnswers_FailsAtTheHandshakeBound()
        {
            const int timeoutMillis = 500;
            var provider = new SslStreamTlsProvider(timeoutMillis);
            using var server = BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                ReadConnectRequest(stream);
                var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                stream.Write(reply, 0, reply.Length);
                stream.Flush();
                ClientHelloCapture.ReadHandshakeMessage(stream);
                BouncyCastleLoopbackServer.DrainUntilClosed(stream); // the tunnel goes silent
            });

            using var pool = new TcpConnectionPool(tlsBackend: TlsBackend.SslStream);
            var connector = new ProxyConnector(pool, TlsBackend.SslStream, http2ThroughConnectTunnels: false);
            var proxy = new ProxySettings { Address = new Uri("http://127.0.0.1:" + server.Port) };

            var stopwatch = Stopwatch.StartNew();
            var ex = AssertAsync.ThrowsAsync<IOException>(async () =>
            {
                var stream = await BouncyCastleLoopbackServer.ConnectAsync(server.Port).ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await connector.EstablishConnectTunnelAsync(
                    stream, "localhost", 443, proxy, includeAuth: false, cts.Token, provider).ConfigureAwait(false);
            });
            stopwatch.Stop();

            Assert.IsInstanceOf<TimeoutException>(ex.InnerException, ex.ToString());
            Assert.Less(stopwatch.ElapsedMilliseconds, 15000,
                "The tunnel handshake must fail at its bound, not at the 30 s caller timeout.");
        }

        // ---- #927 ----------------------------------------------------------------------------

        [Test]
        public void SslStream_BuildAlpnOptions_OffersAnUnknownNameAlone()
        {
            var options = SslStreamTlsProvider.BuildAlpnOptions("example.com", new[] { "spdy/3" });

            CollectionAssert.AreEqual(
                new[] { new SslApplicationProtocol("spdy/3") }, options.ApplicationProtocols,
                "An offered name must reach the ClientHello, not be dropped.");
        }

        [Test]
        public void SslStream_BuildAlpnOptions_NameTheWireCannotCarry_Throws()
        {
            Assert.Throws<ArgumentException>(
                () => SslStreamTlsProvider.BuildAlpnOptions("example.com", new[] { string.Empty }));
        }

        // ---- helpers -------------------------------------------------------------------------

        private static async Task<TlsResult> HandshakeAsync(ITlsProvider provider, int port, string[] alpn)
        {
            // Only failing handshakes use this helper; the provider disposes the stream on failure.
            var stream = await BouncyCastleLoopbackServer.ConnectAsync(port).ConfigureAwait(false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await provider.WrapAsync(stream, "localhost", alpn, cts.Token).ConfigureAwait(false);
        }

        // A TLS 1.2 ServerHello (TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256) with renegotiation_info and
        // an ALPN extension selecting <paramref name="selected"/>, in one record.
        private static void WriteServerHello(Stream stream, string selected)
        {
            var name = Encoding.ASCII.GetBytes(selected);
            var hello = new MemoryStream();
            hello.WriteByte(0x03);
            hello.WriteByte(0x03);
            for (int i = 0; i < 32; i++)
                hello.WriteByte(0x5A);
            hello.WriteByte(0x00); // empty session id
            hello.WriteByte(0xC0);
            hello.WriteByte(0x2F);
            hello.WriteByte(0x00); // no compression

            int alpnData = 2 + 1 + name.Length;
            int extensions = 5 + 4 + alpnData;
            WriteUInt16(hello, extensions);
            hello.Write(new byte[] { 0xFF, 0x01, 0x00, 0x01, 0x00 }, 0, 5);
            WriteUInt16(hello, 0x0010);
            WriteUInt16(hello, alpnData);
            WriteUInt16(hello, 1 + name.Length);
            hello.WriteByte((byte)name.Length);
            hello.Write(name, 0, name.Length);

            int messageLength = 4 + (int)hello.Length;
            var record = new MemoryStream();
            record.WriteByte(ClientHelloCapture.HandshakeRecord);
            record.WriteByte(0x03);
            record.WriteByte(0x03);
            WriteUInt16(record, messageLength);
            record.WriteByte(2); // server_hello
            record.WriteByte((byte)(hello.Length >> 16));
            record.WriteByte((byte)(hello.Length >> 8));
            record.WriteByte((byte)hello.Length);
            hello.WriteTo(record);

            var bytes = record.ToArray();
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        private static void WriteUInt16(Stream stream, int value)
        {
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        // Reads a CONNECT request up to the blank line that ends its header block.
        private static void ReadConnectRequest(Stream stream)
        {
            var one = new byte[1];
            int matched = 0;
            var terminator = new byte[] { (byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n' };
            for (int total = 0; total < 16384; total++)
            {
                BouncyCastleLoopbackServer.ReadExact(stream, one, 1);
                matched = one[0] == terminator[matched] ? matched + 1 : (one[0] == '\r' ? 1 : 0);
                if (matched == terminator.Length)
                    return;
            }

            throw new InvalidDataException("CONNECT request header block too long.");
        }

        private sealed class DisposeCountingStream : MemoryStream
        {
            private int _disposals;

            public int Disposals => Volatile.Read(ref _disposals);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    Interlocked.Increment(ref _disposals);
                base.Dispose(disposing);
            }
        }
    }
}
