using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #841: BouncyCastle's synchronous Read and Write need an inner stream that has them. Over a socket channel
    /// they fail with its <see cref="NotSupportedException"/> instead of blocking a thread; asynchronous I/O and
    /// disposal (close_notify, #910) do not depend on them.
    /// </summary>
    [TestFixture]
    public class BouncyCastleSocketModeSyncIoTests
    {
        [Test]
        public void SyncReadAndWrite_OverASocketChannel_ThrowNotSupported()
        {
            BouncyCastleStreamHarness.RunWithServer(EchoOneByte, async (provider, port) =>
            {
                var channel = await BouncyCastleStreamHarness.ConnectSaeaAsync(port);
                using var secure = await BouncyCastleStreamHarness.HandshakeAsync(provider, new SocketChannelStream(channel));
                var buffer = new byte[1];

                Assert.Throws<NotSupportedException>(() => secure.Read(buffer, 0, 1));

                // The refused Read took nothing: the connection still works.
                await secure.WriteAsync(new byte[] { 5 }, 0, 1, CancellationToken.None);
                Assert.AreEqual(1, await secure.ReadAsync(buffer, 0, 1, CancellationToken.None));
                Assert.AreEqual(5, buffer[0]);

                // The refused Write lost an encrypted record, so nothing may be sent after the gap.
                Assert.Throws<NotSupportedException>(() => secure.Write(buffer, 0, 1));
                try
                {
                    await secure.WriteAsync(buffer, 0, 1, CancellationToken.None);
                    Assert.Fail("a write after a lost record must fail");
                }
                catch (IOException)
                {
                }
            });
        }

        private static void EchoOneByte(Stream stream)
        {
            var received = new byte[1];
            BouncyCastleLoopbackServer.ReadExact(stream, received, 1);
            stream.Write(received, 0, 1);
            stream.Flush();
            BouncyCastleLoopbackServer.DrainUntilClosed(stream);
        }
    }
}
