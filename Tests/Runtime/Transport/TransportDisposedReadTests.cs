using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #1722: a transport disposed during an HTTP/1.1 read closes the connection, so the read can fail with the
    /// stream's <see cref="ObjectDisposedException"/>. The caller gets the transport-disposed
    /// <see cref="UHttpErrorType.NetworkError"/>, never <see cref="UHttpErrorType.Unknown"/>. The streams here
    /// always fail that way, which a real socket does only for some interleavings.
    /// </summary>
    [TestFixture]
    public class TransportDisposedReadTests
    {
        [TestCase(nameof(Http11ResponseBodyKind.ContentLength), false)]
        [TestCase(nameof(Http11ResponseBodyKind.ContentLength), true)]
        [TestCase(nameof(Http11ResponseBodyKind.Chunked), false)]
        [TestCase(nameof(Http11ResponseBodyKind.Chunked), true)]
        [TestCase(nameof(Http11ResponseBodyKind.ReadToEnd), false)]
        [TestCase(nameof(Http11ResponseBodyKind.ReadToEnd), true)]
        public void BodyRead_StreamDisposedByTheTransport_IsTransportDisposedNetworkError(
            string kindName, bool drain)
        {
            // The enum is internal, so a public test method cannot take it.
            var kind = (Http11ResponseBodyKind)Enum.Parse(typeof(Http11ResponseBodyKind), kindName);
            AssertAsync.Run(async () =>
            {
                using var lifetime = new CancellationTokenSource();
                var closed = new ObjectDisposedException("stream");
                var source = NewSource(kind, lifetime.Token, () =>
                {
                    lifetime.Cancel();
                    return closed;
                });

                var failure = await CaptureAsync(() => ReadAsync(source, drain));

                AssertTransportDisposed(failure);
                Assert.AreSame(closed, ((UHttpException)failure).HttpError.InnerException);
            });
        }

        [Test]
        public void BodyRead_BodyClosedByTheCaller_KeepsObjectDisposedException()
        {
            AssertAsync.Run(async () =>
            {
                using var lifetime = new CancellationTokenSource();
                Http11ResponseBodySource source = null;
                source = NewSource(Http11ResponseBodyKind.ContentLength, lifetime.Token, () =>
                {
                    source.Abort();
                    lifetime.Cancel();
                    return new ObjectDisposedException("stream");
                });

                var failure = await CaptureAsync(() => ReadAsync(source, drain: false));

                Assert.IsInstanceOf<ObjectDisposedException>(failure, failure?.ToString());
            });
        }

        [Test]
        public void HeadRead_StreamDisposedByTheTransport_IsTransportDisposedNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                    using var tcp = new TcpClient();
                    await tcp.ConnectAsync(IPAddress.Loopback, port);

                    using var pool = new TcpConnectionPool();
                    using var transport = new RawSocketTransport(pool);
                    var stream = new FailingReadStream(() =>
                    {
                        transport.Dispose();
                        return new ObjectDisposedException("stream");
                    });
                    AddIdleConnection(pool, new PooledConnection(tcp.Client, stream, "127.0.0.1", port, false));

                    using var client = new UHttpClient(new UHttpClientOptions
                    {
                        AllowCleartext = true,
                        Transport = transport,
                        DisposeTransport = false
                    });
                    var failure = await CaptureAsync(async () =>
                    {
                        using var response = await client.Get($"http://127.0.0.1:{port}/head").SendBufferedAsync();
                    });

                    Assert.AreEqual(1, stream.ReadCount, "the request did not use the prepared connection once");
                    AssertTransportDisposed(failure);
                }
                finally
                {
                    listener.Stop();
                }
            });
        }

        [Test]
        public void HeadReadMapping_ObjectDisposed_IsTransportDisposedOnlyWithoutCallerCancellation()
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);

            AssertTransportDisposed(RawSocketTransport.MapDispatchAttemptFailure(
                new ObjectDisposedException("stream"),
                request,
                new RequestContext(request),
                timeout,
                caller.Token,
                transportDisposed: true));

            caller.Cancel();
            Assert.IsInstanceOf<OperationCanceledException>(RawSocketTransport.MapDispatchAttemptFailure(
                new OperationCanceledException("head read", new ObjectDisposedException("stream")),
                request,
                new RequestContext(request),
                timeout,
                caller.Token,
                transportDisposed: true));
        }

        private static void AssertTransportDisposed(Exception failure)
        {
            Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
            var error = ((UHttpException)failure).HttpError;
            Assert.AreEqual(UHttpErrorType.NetworkError, error.Type, failure.ToString());
            StringAssert.Contains("transport was disposed", error.Message);
        }

        private static Task ReadAsync(Http11ResponseBodySource source, bool drain) =>
            drain
                ? source.DrainAsync(CancellationToken.None).AsTask()
                : source.ReadAsync(new byte[16], CancellationToken.None).AsTask();

        private static Http11ResponseBodySource NewSource(
            Http11ResponseBodyKind kind, CancellationToken transportLifetimeToken, Func<Exception> failRead)
        {
            var reader = new BufferedStreamReader(new FailingReadStream(failRead));
            reader.BeginBody();
            var head = new ParsedResponseHead(reader)
            {
                StatusCode = 200,
                Headers = HttpHeaders.Empty,
                KeepAlive = false,
                BodyKind = kind,
                ContentLength = kind == Http11ResponseBodyKind.ContentLength ? 100 : (long?)null
            };

            // The token of a streamed body: only the transport's lifetime, no request deadline.
            return new Http11ResponseBodySource(
                head,
                settleConnection: null,
                settleState: null,
                CancellationToken.None,
                TimeSpan.FromSeconds(30),
                transportLifetimeToken: transportLifetimeToken);
        }

        private static void AddIdleConnection(TcpConnectionPool pool, PooledConnection connection)
        {
            var idleField = typeof(TcpConnectionPool).GetField(
                "_idleConnections",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(idleField);
            var idle = (ConcurrentDictionary<string, IdleConnectionStack>)idleField.GetValue(pool);
            idle.GetOrAdd(
                    TcpConnectionPool.BuildConnectionKey(connection.Host, connection.Port, false),
                    _ => new IdleConnectionStack())
                .Push(connection);
        }

        private static async Task<Exception> CaptureAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>Drops writes; every read runs the callback and fails with the exception it returns.</summary>
        private sealed class FailingReadStream : Stream
        {
            private readonly Func<Exception> _failRead;
            private int _readCount;

            public FailingReadStream(Func<Exception> failRead)
            {
                _failRead = failRead;
            }

            public int ReadCount => Volatile.Read(ref _readCount);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _readCount);
                return Task.FromException<int>(_failRead());
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(ReadAsync(Array.Empty<byte>(), 0, 0, cancellationToken));

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                default;

            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
