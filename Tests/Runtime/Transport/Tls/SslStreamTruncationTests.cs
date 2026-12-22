using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #926: what the SslStream backend's secure stream (the raw <see cref="SslStream"/> that
    /// <c>SslStreamTlsProvider.WrapAsync</c> returns as <c>TlsResult.SecureStream</c>) reports when the
    /// peer's TCP connection ends with or without close_notify (RFC 8446 section 6.1), and what the
    /// HTTP/1.1 parser makes of it (RFC 9112 sections 6.3 and 9.8). The BouncyCastle counterpart is
    /// <see cref="BouncyCastleTruncationTests"/>.
    /// </summary>
    /// <remarks>
    /// The client here is a plain <see cref="SslStream"/> that pins the committed test certificate:
    /// the provider itself rejects that self-signed certificate (correctly), and the property under
    /// test is the end-of-stream behaviour of the SslStream class, which the provider passes through
    /// unwrapped. Recorded on .NET 8 (CoreCLR, Linux); Unity Mono and IL2CPP are confirmed by the
    /// host-editor and device runs.
    /// </remarks>
    [TestFixture]
    public class SslStreamTruncationTests
    {
        private const string CloseDelimitedResponse = "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\npartial-body";

        private enum ServerEnd
        {
            /// <summary>close_notify, then the TCP close: a clean TLS closure.</summary>
            CloseNotify,

            /// <summary>TCP close right after the last complete record: no close_notify.</summary>
            TcpCloseAtRecordBoundary,

            /// <summary>Only the first half of the last record reaches the wire, then the TCP close.</summary>
            TcpCloseMidRecord,
        }

        [Test]
        public void RecordBoundaryCut_WithoutCloseNotify_ReadsLikeACleanClosure()
        {
            // RFC 8446 section 6.1: a transport close before close_notify means the receiver cannot know
            // that all data arrived. SslStream reports it exactly as it reports a clean closure: the
            // data, then a 0-byte read, no exception. Nothing on the stream tells the two apart.
            var clean = RunScenario(ServerEnd.CloseNotify, ReadAllAsync);
            var cut = RunScenario(ServerEnd.TcpCloseAtRecordBoundary, ReadAllAsync);

            Assert.AreEqual(CloseDelimitedResponse, clean, "Clean closure");
            Assert.AreEqual(CloseDelimitedResponse, cut,
                "A record-boundary cut without close_notify reads as a clean end of stream on this runtime.");
        }

        [Test]
        public void MidRecordCut_FailsTheRead()
        {
            // A cut inside a record is detectable: the record cannot be authenticated.
            Assert.Catch<IOException>(() => RunScenario(ServerEnd.TcpCloseMidRecord, ReadAllAsync));
        }

        [Test]
        public void CloseDelimitedBody_CutAtRecordBoundaryWithoutCloseNotify_IsUnverifiableAndReturned()
        {
            // RFC 9112 section 9.8: a body without Content-Length or chunking is complete only if a
            // closure alert arrived. Over SslStream that cannot be checked (test above), so the
            // parser returns the body it read; the SslStream backend documents close-delimited
            // bodies as unverifiable (SslStreamTlsProvider remarks). BouncyCastle fails them.
            var body = RunScenario(ServerEnd.TcpCloseAtRecordBoundary, ParseBodyAsync);

            Assert.AreEqual("partial-body", body);
        }

        [Test]
        public void CloseDelimitedBody_CutMidRecord_FailsTheResponse()
        {
            var ex = Assert.Catch(() => RunScenario(ServerEnd.TcpCloseMidRecord, ParseBodyAsync));

            Assert.IsTrue(ex is IOException || ex is UHttpException, ex.ToString());
        }

        [Test]
        public void ContentLengthBody_CutWithoutCloseNotify_FailsTheResponse()
        {
            // RFC 9112 section 9.8: with Content-Length the length, not the closure, decides
            // completeness, so a cut is detected on every backend.
            var ex = Assert.Catch(() => RunScenario(
                ServerEnd.TcpCloseAtRecordBoundary,
                ParseBodyAsync,
                "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\npartial-body"));

            Assert.IsTrue(ex is IOException || ex is UHttpException, ex.ToString());
        }

        private static async Task<string> ReadAllAsync(Stream stream)
        {
            var collected = new MemoryStream();
            var buffer = new byte[1024];
            while (true)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read == 0)
                    return Encoding.ASCII.GetString(collected.ToArray());
                collected.Write(buffer, 0, read);
            }
        }

        private static async Task<string> ParseBodyAsync(Stream stream)
        {
            var parsed = await Http11ResponseParser.ParseAsync(stream, HttpMethod.GET, CancellationToken.None)
                .ConfigureAwait(false);
            try
            {
                Assert.AreEqual((int)HttpStatusCode.OK, parsed.StatusCode);
                var collected = new MemoryStream();
                foreach (var segment in parsed.EnumerateBodySegments())
                    collected.Write(segment.ToArray(), 0, segment.Length);
                return Encoding.ASCII.GetString(collected.ToArray());
            }
            finally
            {
                parsed.ReleaseBodyBuffers();
            }
        }

        /// <summary>
        /// Runs one TLS 1.2 loopback exchange: the server writes <paramref name="response"/> in one
        /// record and ends the connection as <paramref name="end"/> says; the client runs
        /// <paramref name="client"/> on its authenticated SslStream. Rethrows the client's exception.
        /// </summary>
        private static string RunScenario(
            ServerEnd end,
            Func<Stream, Task<string>> client,
            string response = CloseDelimitedResponse)
        {
            var certificate = LocalTlsTestServer.TryCreateLocalhostCertificate();
            if (certificate == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return null;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var server = ServeAsync(listener, certificate, end, Encoding.ASCII.GetBytes(response));
                string result = null;
                Exception clientError = null;
                AssertAsync.Run(async () =>
                {
                    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                    string pinned = certificate.GetCertHashString();
                    using var ssl = new SslStream(
                        new NetworkStream(socket, ownsSocket: false),
                        leaveInnerStreamOpen: false,
                        // Test-only pin of the committed self-signed certificate (see class remarks).
                        (sender, presented, chain, errors) =>
                            presented != null && presented.GetCertHashString() == pinned);
                    await ssl.AuthenticateAsClientAsync("localhost", null, SslProtocols.Tls12, false)
                        .ConfigureAwait(false);
                    try
                    {
                        result = await client(ssl).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        clientError = ex;
                    }

                    await server.ConfigureAwait(false);
                });

                if (clientError != null)
                    throw clientError;
                return result;
            }
            finally
            {
                listener.Stop();
                certificate.Dispose();
            }
        }

        private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate, ServerEnd end, byte[] response)
        {
            using var tcp = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
            var cutter = new CuttingStream(tcp.GetStream());
            using var ssl = new SslStream(cutter, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false).ConfigureAwait(false);

            cutter.CutNextWrite = end == ServerEnd.TcpCloseMidRecord;
            await ssl.WriteAsync(response, 0, response.Length).ConfigureAwait(false);
            await ssl.FlushAsync().ConfigureAwait(false);

            if (end == ServerEnd.CloseNotify)
                await ssl.ShutdownAsync().ConfigureAwait(false);

            // The TCP close under the TLS session; for the cuts no close_notify was sent.
            tcp.Client.Shutdown(SocketShutdown.Both);
        }

        /// <summary>Forwards to the inner stream; when armed, the next write sends only its first half.</summary>
        private sealed class CuttingStream : Stream
        {
            private readonly Stream _inner;
            private int _cut;

            public CuttingStream(Stream inner) => _inner = inner;

            public bool CutNextWrite
            {
                set => Volatile.Write(ref _cut, value ? 1 : 0);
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

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                _inner.ReadAsync(buffer, offset, count, ct);

            public override void Write(byte[] buffer, int offset, int count) =>
                _inner.Write(buffer, offset, Trim(count));

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                _inner.WriteAsync(buffer, offset, Trim(count), ct);

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
                _inner.WriteAsync(buffer.Slice(0, Trim(buffer.Length)), ct);

            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            private int Trim(int count) => Interlocked.Exchange(ref _cut, 0) == 1 ? count / 2 : count;
        }
    }
}
