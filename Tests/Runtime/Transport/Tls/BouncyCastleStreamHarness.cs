using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>Connects a BouncyCastle TLS stream to a loopback TLS server for the buffer and allocation tests (#908, #909, #911).</summary>
    internal static class BouncyCastleStreamHarness
    {
        public static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The provider. The certificate is loaded first: that registers its test trust anchor, without which
        /// the backend is refused on Linux (#934) and the test would skip in the Unity-free unit job.
        /// </summary>
        public static ITlsProvider GetProvider()
        {
            LocalTlsTestServer.TryCreateLocalhostCertificate()?.Dispose();
            return BouncyCastleLoopbackServer.GetProviderOrFail();
        }

        public static void RunWithServer(Action<Stream> handler, Func<ITlsProvider, int, Task> body)
        {
            var provider = GetProvider();
            using var server = BouncyCastleLoopbackServer.TryStartTls(handler);
            if (server == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return;
            }

            AssertAsync.Run(() => body(provider, server.Port));
        }

        public static async Task<Stream> HandshakeAsync(ITlsProvider provider, Stream inner)
        {
            using var cts = new CancellationTokenSource(Bound);
            var tls = await provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token).ConfigureAwait(false);
            return tls.SecureStream;
        }

        /// <summary>A SAEA channel connected to the loopback port; a <see cref="SocketChannelStream"/> over it owns the socket.</summary>
        public static async Task<SaeaSocketChannel> ConnectSaeaAsync(int port, SocketChannelOptions options = null)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                return new SaeaSocketChannel(socket, options);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>Reads until the peer closes, in full-record steps.</summary>
        public static void Drain(Stream stream)
        {
            var buffer = new byte[32 * 1024];
            try
            {
                while (stream.Read(buffer, 0, buffer.Length) > 0)
                {
                    // Discard: only the close matters.
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public static async Task AwaitBounded(Task task, string because)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Bound)).ConfigureAwait(false);
            Assert.AreSame(task, winner, because);
        }
    }
}
