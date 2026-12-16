using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #1173: input the BouncyCastle stream already took off the socket past a complete HTTP/1.1
    /// response (decrypted plaintext, or a partial record) is invisible to <c>Socket.Available</c>
    /// and to the response reader (which never pulled it). The next request on a reused connection would
    /// parse it as its response, so the pool must close the connection instead (RFC 9112
    /// Section 9.3).
    /// </summary>
    [TestFixture]
    public class TlsBufferedPlaintextPoolingTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        private static readonly byte[] Response =
            Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");

        // A forged second response the server appends after the first one.
        private static readonly byte[] Trailing =
            Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nforged");

        [Test]
        public void ReturnToPool_ClosesConnection_WhenBouncyCastleHoldsPlaintextPastResponse()
        {
            RunScenario(sendTrailing: true, expectPooled: false);
        }

        [Test]
        public void ReturnToPool_ClosesConnection_WhenBouncyCastleHoldsPartialRecordPastResponse()
        {
            // The start of a record the engine cannot decrypt yet: the peer still sent bytes past
            // the response, so the connection state is just as unknown.
            RunScenario(sendTrailing: false, expectPooled: false, offerPartialRecord: true);
        }

        [Test]
        public void ReturnToPool_PoolsConnection_WhenResponseWasReadExactly()
        {
            // Control: the same exchange without trailing bytes stays reusable, so the tests above
            // fail for the buffered input, not for the fixture.
            RunScenario(sendTrailing: false, expectPooled: true);
        }

        private static void RunScenario(bool sendTrailing, bool expectPooled, bool offerPartialRecord = false)
        {
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();

            // One Write of a few dozen bytes is one TLS record, so the client engine decrypts the
            // response and the trailing bytes together, before the first byte is returned.
            var payload = new byte[Response.Length + (sendTrailing ? Trailing.Length : 0)];
            Buffer.BlockCopy(Response, 0, payload, 0, Response.Length);
            if (sendTrailing)
                Buffer.BlockCopy(Trailing, 0, payload, Response.Length, Trailing.Length);

            using var server = BouncyCastleLoopbackServer.TryStartTls(stream =>
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
                BouncyCastleLoopbackServer.DrainUntilClosed(stream);
            });
            if (server == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return;
            }

            AssertAsync.Run(async () =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, server.Port);
                var inner = new NetworkStream(socket, ownsSocket: true);

                TlsResult tls;
                using (var handshakeCts = new CancellationTokenSource(Bound))
                {
                    tls = await provider.WrapAsync(inner, "localhost", Array.Empty<string>(), handshakeCts.Token);
                }

                var secure = tls.SecureStream;
                var connection = new PooledConnection(socket, secure, "localhost", server.Port, isSecure: true);
                using var pool = new TcpConnectionPool(maxConnectionsPerHost: 1);
                try
                {
                    // The response reader consumes exactly the self-delimited message.
                    var received = new byte[Response.Length];
                    var read = BouncyCastleLoopbackServer.ReadExactAsync(secure, received, received.Length);
                    Assert.AreSame(read, await Task.WhenAny(read, Task.Delay(Bound)), "The response must arrive.");
                    await read;
                    CollectionAssert.AreEqual(Response, received);

                    if (offerPartialRecord)
                        OfferPartialRecord(secure);

                    Assert.IsInstanceOf<ITlsBufferedInput>(secure,
                        "The BouncyCastle stream must report its buffered input.");
                    Assert.AreEqual(!expectPooled, ((ITlsBufferedInput)secure).HasBufferedInput);

                    // The settle path of a complete keep-alive response (Http11ResponseBodySource).
                    var lease = new ConnectionLease(pool, new SemaphoreSlim(0, 1), connection);
                    lease.ReturnToPool();

                    Assert.AreEqual(expectPooled ? 1 : 0, IdleCount(pool),
                        expectPooled
                            ? "A connection with nothing past the response must be pooled."
                            : "Bytes past the response must keep the connection out of the pool.");
                    Assert.AreEqual(expectPooled, connection.IsAlive,
                        "A connection kept out of the pool must be closed.");
                }
                finally
                {
                    connection.Dispose();
                }
            });
        }

        /// <summary>
        /// Hands the engine the header and first bytes of an application_data record, as if they
        /// arrived in the same socket read as the response. The test assembly does not reference the
        /// BouncyCastle assembly, so the engine is reached by reflection; no read is in progress.
        /// </summary>
        private static void OfferPartialRecord(System.IO.Stream secure)
        {
            var protocolField = secure.GetType().GetField("_protocol", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(protocolField, "BouncyCastleTlsStream._protocol not found.");
            var protocol = protocolField.GetValue(secure);
            var offerInput = protocol.GetType().GetMethod(
                "OfferInput",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(byte[]), typeof(int), typeof(int) },
                null);
            Assert.IsNotNull(offerInput, "TlsProtocol.OfferInput(byte[], int, int) not found.");

            // application_data (23), legacy version 3.3, length 64: only 3 of its 64 bytes follow.
            var partial = new byte[] { 23, 3, 3, 0, 64, 1, 2, 3 };
            offerInput.Invoke(protocol, new object[] { partial, 0, partial.Length });
        }

        private static int IdleCount(TcpConnectionPool pool)
        {
            var idleField = typeof(TcpConnectionPool).GetField(
                "_idleConnections",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(idleField, "TcpConnectionPool._idleConnections not found.");
            var idle = (ConcurrentDictionary<string, ConcurrentQueue<PooledConnection>>)idleField.GetValue(pool);
            int count = 0;
            foreach (var queue in idle.Values)
                count += queue.Count;
            return count;
        }
    }
}
