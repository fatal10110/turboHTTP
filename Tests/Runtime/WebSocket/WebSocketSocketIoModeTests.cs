using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Tests.Transport.Tls;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1964: <see cref="WebSocketConnectionOptions.SocketIoMode"/> selects the socket I/O of a WebSocket connection.
    /// In each mode a connection opens, carries messages and closes, and cancelling a pending handshake ends the
    /// connect (#226) and releases the socket once the abandoned read ended (#384).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketSocketIoModeTests
    {
        // Guard only: it never synchronizes a test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        /// <summary>The step of the connect that waits for a peer that never answers.</summary>
        public enum Pending
        {
            ProxyConnect,
            TlsHandshake,
            Upgrade
        }

        private byte[][] _savedAnchors;

        [SetUp]
        public void SaveTrustAnchors() => _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();

        // Loading the test certificate trusts it process-wide.
        [TearDown]
        public void RestoreTrustAnchors() => ServerCertificateVerifier.RestoreTestTrustAnchors(_savedAnchors);

        [Test]
        public void Option_DefaultsToNetworkStream_AndCloneKeepsIt()
        {
            var options = new WebSocketConnectionOptions();
            Assert.AreEqual(SocketIoMode.NetworkStream, options.SocketIoMode);

            foreach (SocketIoMode mode in new[] { SocketIoMode.Saea, SocketIoMode.PollSelect })
            {
                options.SocketIoMode = mode;
                Assert.DoesNotThrow(options.Validate);
                Assert.AreEqual(mode, options.Clone().SocketIoMode);
            }
        }

        [TestCase(-1)]
        [TestCase(3)]
        public void Option_UnknownValue_FailsValidation(int value)
        {
            var options = new WebSocketConnectionOptions { SocketIoMode = (SocketIoMode)value };

            var ex = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);

            Assert.AreEqual(nameof(WebSocketConnectionOptions.SocketIoMode), ex.ParamName);
        }

        [TestCase(SocketIoMode.NetworkStream, typeof(HoldingNetworkStream))]
        [TestCase(SocketIoMode.Saea, typeof(SocketChannelStream))]
        [TestCase(SocketIoMode.PollSelect, typeof(SocketChannelStream))]
        public void Connect_OpensTheStreamOfTheMode(SocketIoMode mode, Type expected)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new SilentPeer();
                using var transport = new RawSocketWebSocketTransport();

                using var stream = await transport.ConnectAsync(peer.Uri("ws"), CreateOptions(mode), CancellationToken.None);

                Assert.IsInstanceOf(expected, stream);
            }, Guard);
        }

        [TestCase(SocketIoMode.NetworkStream)]
        [TestCase(SocketIoMode.Saea)]
        [TestCase(SocketIoMode.PollSelect)]
        public void Messages_RoundTrip_AndTheCloseHandshakeCompletes(SocketIoMode mode)
        {
            AssertAsync.Run(async () =>
            {
                using var server = new WebSocketTestServer();
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());
                WebSocketCloseCode? closedWith = null;
                client.OnClosed += (code, _) => closedWith = code;
                await client.ConnectAsync(server.CreateUri("/io-mode"), CreateOptions(mode), CancellationToken.None);

                await AssertEchoesAsync(client);
                await client.CloseAsync(WebSocketCloseCode.NormalClosure, "done", CancellationToken.None);

                Assert.AreEqual(WebSocketState.Closed, client.State);
                Assert.AreEqual(WebSocketCloseCode.NormalClosure, closedWith);
            }, Guard);
        }

        [TestCase(SocketIoMode.NetworkStream)]
        [TestCase(SocketIoMode.Saea)]
        [TestCase(SocketIoMode.PollSelect)]
        public void Messages_RoundTrip_OverTlsThroughAProxy(SocketIoMode mode)
        {
            AssertAsync.Run(async () =>
            {
                using var certificate = LoadCertificate();
                using var server = new WebSocketTestServer(new WebSocketTestServerOptions { ServerCertificate = certificate });
                using var proxy = new WebSocketTestProxyServer();
                await using var client = new WebSocketClient(new RawSocketWebSocketTransport());
                var options = CreateOptions(mode);
                options.TlsBackend = TlsBackend.BouncyCastle;
                options.ProxySettings = new WebSocketProxySettings(new Uri("http://127.0.0.1:" + proxy.Port));

                await client.ConnectAsync(server.CreateSecureUri("/io-mode"), options, CancellationToken.None);

                await AssertEchoesAsync(client);
                Assert.AreEqual(1, proxy.ConnectionCount);
            }, Guard);
        }

        [Test]
        public void PendingHandshake_CallerCancel_ThrowsAndReleasesTheSocket(
            [Values(SocketIoMode.NetworkStream, SocketIoMode.Saea, SocketIoMode.PollSelect)] SocketIoMode mode,
            [Values] Pending step)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new SilentPeer();
                using var transport = CreateTransport(out var dialed);
                await using var client = new WebSocketClient(transport);
                using var cts = new CancellationTokenSource();

                var connect = client.ConnectAsync(peer.Uri(step == Pending.TlsHandshake ? "wss" : "ws"),
                    CreateOptions(mode, step, peer), cts.Token);
                await WithinGuardAsync(peer.RequestArrived, "the client never sent its first bytes");
                cts.Cancel();

                Assert.IsInstanceOf<OperationCanceledException>(await FailureOfAsync(connect));
                await WithinGuardAsync(peer.ClosedByClient, "the peer never saw the connection end");
                AssertReleased(await dialed);
            }, Guard + Guard);
        }

        [Test]
        public void PendingHandshake_HandshakeTimeout_FailsAsTimeoutAndReleasesTheSocket(
            [Values(SocketIoMode.NetworkStream, SocketIoMode.Saea, SocketIoMode.PollSelect)] SocketIoMode mode,
            [Values(Pending.ProxyConnect, Pending.Upgrade)] Pending step)
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new SilentPeer();
                using var transport = CreateTransport(out var dialed);
                await using var client = new WebSocketClient(transport);
                var options = CreateOptions(mode, step, peer);
                options.HandshakeTimeout = TimeSpan.FromMilliseconds(300);

                var failure = await FailureOfAsync(client.ConnectAsync(peer.Uri("ws"), options, CancellationToken.None));

                Assert.AreEqual(WebSocketError.Timeout, (failure as WebSocketException)?.Error, failure.ToString());
                await WithinGuardAsync(peer.ClosedByClient, "the peer never saw the connection end");
                AssertReleased(await dialed);
            }, Guard + Guard);
        }

        /// <summary>
        /// The dispose of a connection runs inside token callbacks (#226), and in PollSelect mode the continuation
        /// that releases such a callback's registration runs on the poll thread and waits for the callback. A
        /// dispose that waited for the poll thread would stall both until its bound and then close the socket
        /// under that thread.
        /// </summary>
        [Test]
        public void PollSelect_DisposeWhileThePollThreadIsBusy_LeavesTheCloseToThatThread()
        {
            AssertAsync.Run(async () =>
            {
                using var peer = new SilentPeer();
                using var transport = CreateTransport(out var dialed);
                using var pollThreadHeld = new ManualResetEventSlim();
                using var letGo = new ManualResetEventSlim();
                var stream = await transport.ConnectAsync(
                    peer.Uri("ws"), CreateOptions(SocketIoMode.PollSelect), CancellationToken.None);
                var socket = await dialed;

                var held = ReadThenHoldAsync(stream, pollThreadHeld, letGo);
                await peer.SendAsync(new byte[] { 1 });
                try
                {
                    Assert.IsTrue(pollThreadHeld.Wait(Guard), "the read never completed");
                    stream.Dispose();
                    Assert.IsFalse(IsClosed(socket), "Dispose waited for the poll thread and closed the socket under it");
                }
                finally
                {
                    letGo.Set();
                }

                // Before awaiting the reader, whose continuation would run on the poll thread and hold it again.
                AssertReleased(socket);
                await WithinGuardAsync(held, "the reader never ended");
            }, Guard + Guard);
        }

        private static async Task ReadThenHoldAsync(Stream stream, ManualResetEventSlim holding, ManualResetEventSlim letGo)
        {
            await stream.ReadAsync(new byte[1].AsMemory(), CancellationToken.None).ConfigureAwait(false);
            holding.Set();
            letGo.Wait(Guard);
        }

        private static async Task AssertEchoesAsync(WebSocketClient client)
        {
            await client.SendAsync("over the mode", CancellationToken.None);
            using (var text = await client.ReceiveAsync(CancellationToken.None))
                Assert.AreEqual("over the mode", text.Text);

            // Larger than the 16 KiB socket and TLS record buffers, so it takes several operations each way.
            var payload = new byte[100_000];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i * 31 + 7);
            await client.SendAsync(payload, CancellationToken.None);
            using (var binary = await client.ReceiveAsync(CancellationToken.None))
                Assert.IsTrue(binary.Data.Span.SequenceEqual(payload), "the binary message changed on the way");
        }

        private static System.Security.Cryptography.X509Certificates.X509Certificate2 LoadCertificate()
        {
            var certificate = LocalTlsTestServer.TryCreateLocalhostCertificate();
            if (certificate == null)
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
            // After the load: on Linux the provider is usable only with the anchor the load adds (#934).
            TestRequirements.RequireBouncyCastle();
            return certificate;
        }

        private static WebSocketConnectionOptions CreateOptions(
            SocketIoMode mode, Pending step = Pending.Upgrade, SilentPeer peer = null)
        {
            var options = new WebSocketConnectionOptions
            {
                SocketIoMode = mode,
                TlsBackend = TlsBackend.SslStream,
                HandshakeTimeout = TimeSpan.FromSeconds(60),
                PingInterval = TimeSpan.Zero
            }.AllowLoopbackCleartext();
            if (step == Pending.ProxyConnect)
                options.ProxySettings = new WebSocketProxySettings(new Uri("http://127.0.0.1:" + peer.Port));
            return options;
        }

        /// <summary>A transport whose first connected socket completes <paramref name="dialed"/>.</summary>
        private static RawSocketWebSocketTransport CreateTransport(out Task<Socket> dialed)
        {
            var source = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialed = source.Task;
            return new RawSocketWebSocketTransport
            {
                SocketConnectHook = async (address, port, ct) =>
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(address, port);
                    source.TrySetResult(socket);
                    return socket;
                }
            };
        }

        // The close follows the end of the abandoned read, on another thread.
        private static void AssertReleased(Socket socket) =>
            Assert.IsTrue(SpinWait.SpinUntil(() => IsClosed(socket), Guard), "the socket handle was never released");

        private static bool IsClosed(Socket socket)
        {
            try
            {
                _ = socket.Available;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
            catch (SocketException)
            {
                return false; // shut down, still open
            }
        }

        private static async Task<Exception> FailureOfAsync(Task connect)
        {
            await WithinGuardAsync(Task.WhenAny(connect), "the connect outlived its cancellation or timeout");
            try
            {
                await connect;
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("The connect succeeded against a silent peer.");
            return null;
        }

        private static async Task WithinGuardAsync(Task task, string message)
        {
            Assert.AreSame(task, await Task.WhenAny(task, Task.Delay(Guard)), message);
            await task;
        }

        /// <summary>Accepts one connection and reads it to its end; writes only what <see cref="SendAsync"/> is given.</summary>
        private sealed class SilentPeer : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly TaskCompletionSource<TcpClient> _accepted = NewSource<TcpClient>();
            private readonly TaskCompletionSource<bool> _request = NewSource<bool>();
            private readonly TaskCompletionSource<bool> _closed = NewSource<bool>();

            public SilentPeer()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(RunAsync);
            }

            public int Port { get; }

            /// <summary>Completes with the client's first bytes: its request is out, the answer is what it waits for.</summary>
            public Task RequestArrived => _request.Task;

            public Task ClosedByClient => _closed.Task;

            public Uri Uri(string scheme) =>
                new Uri(scheme + "://" + (scheme == "wss" ? "localhost" : "127.0.0.1") + ":" + Port + "/silent");

            public async Task SendAsync(byte[] data)
            {
                var client = await _accepted.Task;
                await client.GetStream().WriteAsync(data, 0, data.Length);
            }

            public void Dispose()
            {
                _listener.Stop();
                if (_accepted.Task.Status == TaskStatus.RanToCompletion)
                    _accepted.Task.Result.Close();
            }

            private async Task RunAsync()
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync();
                    _accepted.TrySetResult(client);
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    while (await stream.ReadAsync(buffer, 0, buffer.Length) > 0)
                        _request.TrySetResult(true);
                }
                catch (Exception)
                {
                    // A reset by the client also ends the connection; a stopped listener ends the test.
                }

                _closed.TrySetResult(true);
            }

            private static TaskCompletionSource<T> NewSource<T>() =>
                new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
