using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Tcp;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #918: the connection pool is the single owner of the TLS backend. A transport built with a pool
    /// and a different <see cref="TlsBackend"/> argument resolves the provider inside CONNECT tunnels
    /// through the pool (its backend and its resolver seam), as it does for direct connections.
    /// #822: HTTP/2 is identified by one ALPN constant.
    /// </summary>
    [TestFixture]
    public sealed class TunnelTlsOwnerTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [Test]
        public void TunnelHandshake_MismatchedTransportBackend_UsesThePoolsBackendAndResolver()
        {
            var requested = new ConcurrentQueue<TlsBackend>();
            var provider = new RecordingTlsProvider();
            using var transport = new RawSocketTransport(
                new TcpConnectionPool(new TcpConnectionPoolSeams(tlsProviderResolver: backend =>
                {
                    requested.Enqueue(backend);
                    return provider;
                }), tlsBackend: TlsBackend.BouncyCastle),
                TlsBackend.Auto);

            TlsResult result = null;
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(Guard);
                result = await transport.EstablishConnectTunnelAsync(
                    new ReplyStream("HTTP/1.1 200 Connection Established\r\n\r\n"),
                    "origin.example", 443, proxy: null, includeAuth: false, cts.Token).ConfigureAwait(false);
            });

            CollectionAssert.AreEqual(new[] { TlsBackend.BouncyCastle }, requested.ToArray(),
                "The tunnel must resolve its provider through the pool, with the pool's backend.");
            Assert.AreEqual(1, provider.Handshakes);
            Assert.IsNotNull(result);
            Assert.AreEqual(RecordingTlsProvider.Name, result.ProviderName);
        }

        [Test]
        public void HttpsViaProxy_PoolResolverFailure_FailsBeforeAnyProxyConnection()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                var requested = new ConcurrentQueue<TlsBackend>();
                using var transport = new RawSocketTransport(
                    new TcpConnectionPool(new TcpConnectionPoolSeams(tlsProviderResolver: backend =>
                    {
                        requested.Enqueue(backend);
                        throw new TlsHandshakeException(TlsFailureCategory.Configuration, "backend unavailable (test seam)");
                    }), tlsBackend: TlsBackend.BouncyCastle),
                    TlsBackend.Auto);
                using var client = new UHttpClient(new UHttpClientOptions
                {
                    AllowCleartext = true,
                    Transport = transport,
                    DisposeTransport = false,
                    // Bounds the pre-fix behaviour only (a CONNECT the listener never answers).
                    DefaultTimeout = Guard,
                    Proxy = new ProxySettings
                    {
                        Address = new Uri($"http://127.0.0.1:{proxyPort}"),
                        UseEnvironmentVariables = false
                    }
                });

                AssertAsync.ThrowsInstanceOfAsync<UHttpException>(async () =>
                {
                    using var response = await client.Get("https://origin.example/owner").SendBufferedAsync().ConfigureAwait(false);
                });

                CollectionAssert.AreEqual(new[] { TlsBackend.BouncyCastle }, requested.ToArray(),
                    "The tunnel's provider must come from the pool's resolver, before connecting.");
                Assert.IsFalse(listener.Pending(), "A proxy connection was opened for an unusable TLS backend.");
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public void Http2AlpnId_IsOneConstant()
        {
            Assert.AreEqual("h2", AlpnProtocols.H2);
            Assert.AreSame(AlpnProtocols.H2, AlpnProtocols.H2AndHttp11[0]);
            Assert.AreSame(AlpnProtocols.Http11, AlpnProtocols.Http11Only[0]);
        }

        private sealed class RecordingTlsProvider : ITlsProvider
        {
            internal const string Name = "Recording";
            private int _handshakes;

            public int Handshakes => Volatile.Read(ref _handshakes);

            public string ProviderName => Name;

            public bool IsAlpnSupported() => true;

            public Task<TlsResult> WrapAsync(Stream innerStream, string host, string[] alpnProtocols, CancellationToken ct)
            {
                Interlocked.Increment(ref _handshakes);
                return Task.FromResult(new TlsResult(innerStream, null, "1.3", providerName: Name));
            }
        }

        /// <summary>Serves a scripted reply and discards writes.</summary>
        private sealed class ReplyStream : Stream
        {
            private readonly MemoryStream _reply;

            public ReplyStream(string reply)
            {
                _reply = new MemoryStream(Encoding.ASCII.GetBytes(reply));
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => _reply.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromResult(Read(buffer, offset, count));

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(_reply.Read(buffer.Span));

            public override void Write(byte[] buffer, int offset, int count) { }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                default;

            public override void Flush() { }

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
