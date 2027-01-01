using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// One <see cref="SslStream"/> connection (TLS 1.2) to an in-process loopback server that reads uploads of a
    /// fixed size and answers each with one byte (#1989). The client pins the server's test certificate.
    /// </summary>
    internal sealed class SslUploadSession : IDisposable
    {
        private const int ServerReadBytes = 64 * 1024;

        private static readonly TimeSpan ServerExitBound = TimeSpan.FromSeconds(10);

        private readonly TcpListener _listener;
        private readonly byte[] _body;
        private readonly byte[] _answer = new byte[1];
        private Socket _socket;
        private SslStream _tls;

        // Never faults: its result is what ended the server, or null when the client closed the connection.
        private Task<Exception> _server;

        private SslUploadSession(int bodyBytes)
        {
            _body = new byte[bodyBytes];
            new Random(1989).NextBytes(_body);
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        /// <summary>The client's stream below TLS.</summary>
        internal CountingStream Inner { get; private set; }

        /// <summary>Connects and completes the handshake. The session disposes <paramref name="certificate"/>.</summary>
        internal static async Task<SslUploadSession> ConnectAsync(X509Certificate2 certificate, int bodyBytes)
        {
            var pinned = certificate.GetCertHashString();
            var session = new SslUploadSession(bodyBytes);
            session._listener.Start();
            session._server = session.ServeAsync(certificate);
            try
            {
                session._socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await session._socket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)session._listener.LocalEndpoint).Port)
                    .ConfigureAwait(false);
                session.Inner = new CountingStream(new NetworkStream(session._socket, ownsSocket: false));
                session._tls = new SslStream(
                    session.Inner,
                    leaveInnerStreamOpen: false,
                    (sender, presented, chain, errors) => presented != null && presented.GetCertHashString() == pinned);
                await session._tls.AuthenticateAsClientAsync(
                    "localhost", null, SslProtocols.Tls12, checkCertificateRevocation: false).ConfigureAwait(false);
                return session;
            }
            catch (Exception ex)
            {
                var serverFailure = await session.CloseAndGetServerFailureAsync().ConfigureAwait(false);
                if (serverFailure == null)
                    throw;
                throw BothFailed("handshake", ex, serverFailure);
            }
        }

        /// <summary>Uploads the body in writes of <paramref name="writeBytes"/> and waits until the server has all of it.</summary>
        internal async Task UploadAsync(int writeBytes)
        {
            try
            {
                await WriteBodyAsync(writeBytes).ConfigureAwait(false);
                if (await _tls.ReadAsync(_answer, 0, 1).ConfigureAwait(false) != 1)
                    throw new IOException("The upload server closed the connection.");
            }
            catch (Exception ex)
            {
                var serverFailure = await CloseAndGetServerFailureAsync().ConfigureAwait(false);
                if (serverFailure == null)
                    throw;
                throw BothFailed("upload", ex, serverFailure);
            }
        }

        /// <summary>Writes the body in writes of <paramref name="writeBytes"/>, as the HTTP/1.1 serializer does.</summary>
        internal async Task WriteBodyAsync(int writeBytes)
        {
            for (var offset = 0; offset < _body.Length; offset += writeBytes)
            {
                var count = Math.Min(writeBytes, _body.Length - offset);
                await _tls.WriteAsync(new ReadOnlyMemory<byte>(_body, offset, count)).ConfigureAwait(false);
            }

            await _tls.FlushAsync().ConfigureAwait(false);
        }

        public void Dispose()
        {
            _tls?.Dispose();
            _socket?.Dispose();
            // Ends the server: its accept throws, or its read sees the connection closed.
            _listener.Stop();
        }

        /// <summary>Closes the client side and waits, with a bound, for what ended the server; null when nothing failed there.</summary>
        private async Task<Exception> CloseAndGetServerFailureAsync()
        {
            Dispose();
            if (await Task.WhenAny(_server, Task.Delay(ServerExitBound)).ConfigureAwait(false) != _server)
                return new TimeoutException("The upload server did not end after the client closed the connection.");
            return await _server.ConfigureAwait(false);
        }

        // Either side may have failed first: one that fails closes its connection, which then fails the other.
        private static AggregateException BothFailed(string step, Exception client, Exception server) =>
            new AggregateException("The TLS " + step + " failed: the client's failure, then the server's.", client, server);

        private async Task<Exception> ServeAsync(X509Certificate2 certificate)
        {
            try
            {
                using var socket = await _listener.AcceptSocketAsync().ConfigureAwait(false);
                socket.NoDelay = true;
                using var tls = new SslStream(new NetworkStream(socket, ownsSocket: false), leaveInnerStreamOpen: false);
                await tls.AuthenticateAsServerAsync(
                    certificate,
                    clientCertificateRequired: false,
                    enabledSslProtocols: SslProtocols.Tls12,
                    checkCertificateRevocation: false).ConfigureAwait(false);

                var buffer = new byte[ServerReadBytes];
                var received = 0;
                while (true)
                {
                    var read = await tls.ReadAsync(buffer, 0, Math.Min(buffer.Length, _body.Length - received)).ConfigureAwait(false);
                    if (read == 0)
                        return null;

                    received += read;
                    if (received < _body.Length)
                        continue;

                    received = 0;
                    await tls.WriteAsync(buffer, 0, 1).ConfigureAwait(false);
                    await tls.FlushAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                return ex;
            }
            finally
            {
                // Here and not in Dispose: freeing it during the native handshake can corrupt the heap.
                certificate.Dispose();
            }
        }

        /// <summary>
        /// Counts the writes to the stream below TLS. Only the client's flow touches the counters, one call at a time.
        /// </summary>
        internal sealed class CountingStream : Stream
        {
            private readonly Stream _inner;

            internal CountingStream(Stream inner)
            {
                _inner = inner;
            }

            /// <summary>Drops every write from now on: the peer gets nothing, and the connection is of no further use.</summary>
            internal bool DropWrites { get; set; }

            internal int LargestWriteBytes { get; private set; }
            internal int Writes { get; private set; }
            internal long WrittenBytes { get; private set; }

            internal void ResetCounters()
            {
                LargestWriteBytes = 0;
                Writes = 0;
                WrittenBytes = 0;
            }

            /// <summary>Counts one write; false when it must be dropped.</summary>
            private bool Count(int bytes)
            {
                LargestWriteBytes = Math.Max(LargestWriteBytes, bytes);
                Writes++;
                WrittenBytes += bytes;
                return !DropWrites;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Count(count))
                    _inner.Write(buffer, offset, count);
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (Count(buffer.Length))
                    _inner.Write(buffer);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Count(count) ? _inner.WriteAsync(buffer, offset, count, cancellationToken) : Task.CompletedTask;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                Count(buffer.Length) ? _inner.WriteAsync(buffer, cancellationToken) : default;

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override int Read(Span<byte> buffer) => _inner.Read(buffer);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                _inner.ReadAsync(buffer, cancellationToken);

            public override void Flush() => _inner.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
