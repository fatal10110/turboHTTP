using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #718: <see cref="Http2ConnectionManager.Dispose"/> fences the connection inits in flight: nothing is
    /// published into a disposed manager, init-lock waiters fail with a <see cref="UHttpException"/> (never
    /// an <see cref="ObjectDisposedException"/> from a semaphore disposed under them), and a request on a
    /// disposed manager gets a faulted ValueTask instead of a synchronous throw.
    /// </summary>
    [TestFixture]
    public class Http2ConnectionManagerDisposeTests
    {
        private const string OriginHost = "api.example.com";
        private const int OriginPort = 443;
        private const string ProxyHost = "proxy.example.com";
        private const int ProxyPort = 8080;

        // A failure bound only: every awaited event is driven by the test, never by elapsed time.
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Test]
        public void Dispose_DuringInitializeAsync_FailsInitAndLeaksNoConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(Bound);
                var manager = CreateManager();
                var duplex = new TestDuplexStream();
                var tracking = new CountingDisposeStream(duplex.ClientStream);

                var init = manager.GetOrCreateAsync(OriginHost, OriginPort, tracking, CancellationToken.None).AsTask();

                // The client preface and SETTINGS were written: InitializeAsync now awaits the SETTINGS ACK.
                await ReadClientPrefaceAsync(duplex.ServerStream, cts.Token);
                manager.Dispose();
                // The server completes the handshake after the Dispose; the old code then published.
                await TryCompleteHandshakeAsync(duplex.ServerStream, cts.Token);

                var error = await AwaitFailureAsync(init);
                Assert.IsInstanceOf<UHttpException>(error, error.ToString());
                Assert.AreEqual(UHttpErrorType.NetworkError, ((UHttpException)error).HttpError.Type);
                Assert.IsFalse(manager.HasConnection(OriginHost, OriginPort));
                Assert.IsNull(manager.GetIfExists(OriginHost, OriginPort));
                Assert.GreaterOrEqual(tracking.DisposeCallCount, 1, "the initializing connection was not disposed");
            });
        }

        [Test]
        public void Dispose_AfterInitializeBeforePublish_DisposesConnectionInsteadOfPublishing()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(Bound);
                var manager = CreateManager();
                var duplex = new TestDuplexStream();
                var tracking = new CountingDisposeStream(duplex.ClientStream);
                manager.AfterInitializeForTest = manager.Dispose;

                var server = CompleteHandshakeAsync(duplex.ServerStream, cts.Token);
                var init = manager.GetOrCreateAsync(OriginHost, OriginPort, tracking, CancellationToken.None).AsTask();
                await server;

                var error = await AwaitFailureAsync(init);
                Assert.IsInstanceOf<UHttpException>(error, error.ToString());
                Assert.IsFalse(manager.HasConnection(OriginHost, OriginPort));
                Assert.GreaterOrEqual(tracking.DisposeCallCount, 1, "the initialized connection was not disposed");
            });
        }

        [Test]
        public void Dispose_WithInitLockWaiter_WaiterFailsWithUHttpException()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(Bound);
                var manager = CreateManager();
                var holderDuplex = new TestDuplexStream();
                var waiterDuplex = new TestDuplexStream();
                var waiterStream = new CountingDisposeStream(waiterDuplex.ClientStream);

                var holder = manager.GetOrCreateAsync(
                    OriginHost, OriginPort, ProxyHost, ProxyPort, holderDuplex.ClientStream, CancellationToken.None).AsTask();
                await ReadClientPrefaceAsync(holderDuplex.ServerStream, cts.Token);

                // Runs synchronously up to the init-lock wait: the holder owns the lock, so this queues.
                var waiter = manager.GetOrCreateAsync(
                    OriginHost, OriginPort, ProxyHost, ProxyPort, waiterStream, CancellationToken.None).AsTask();
                Assert.IsFalse(waiter.IsCompleted, "the second init did not queue on the init lock");

                manager.Dispose();

                var waiterError = await AwaitFailureAsync(waiter);
                Assert.IsInstanceOf<UHttpException>(waiterError, waiterError.ToString());
                Assert.AreEqual(1, waiterStream.DisposeCallCount, "the waiter's unused stream was not disposed");

                var holderError = await AwaitFailureAsync(holder);
                Assert.IsInstanceOf<UHttpException>(holderError, holderError.ToString());
                Assert.IsFalse(manager.HasConnection(OriginHost, OriginPort, ProxyHost, ProxyPort));
            });
        }

        [Test]
        public void GetOrCreateAsync_OnDisposedManager_ReturnsFaultedValueTask()
        {
            var manager = CreateManager();
            manager.Dispose();
            var direct = new CountingDisposeStream(new MemoryStream());
            var tunnel = new CountingDisposeStream(new MemoryStream());

            ValueTask<Http2Connection> directResult = default;
            ValueTask<Http2Connection> tunnelResult = default;
            Assert.DoesNotThrow(() =>
                directResult = manager.GetOrCreateAsync(OriginHost, OriginPort, direct, CancellationToken.None));
            Assert.DoesNotThrow(() => tunnelResult = manager.GetOrCreateAsync(
                OriginHost, OriginPort, ProxyHost, ProxyPort, tunnel, CancellationToken.None));

            Assert.IsTrue(directResult.IsFaulted);
            Assert.IsTrue(tunnelResult.IsFaulted);
            Assert.IsInstanceOf<ObjectDisposedException>(directResult.AsTask().Exception.InnerException);
            Assert.IsInstanceOf<ObjectDisposedException>(tunnelResult.AsTask().Exception.InnerException);
            Assert.AreEqual(1, direct.DisposeCallCount);
            Assert.AreEqual(1, tunnel.DisposeCallCount);
        }

        private static Http2ConnectionManager CreateManager() =>
            new Http2ConnectionManager(new Http2Options(), new StreamingOptions());

        private static async Task<Exception> AwaitFailureAsync(Task task)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Bound)).ConfigureAwait(false);
            Assert.AreSame(task, winner, "the init did not complete after Dispose");
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ex;
            }

            Assert.Fail("the init succeeded on a disposed manager");
            return null;
        }

        private static async Task ReadClientPrefaceAsync(Stream serverStream, CancellationToken ct)
        {
            await ReadExactlyAsync(serverStream, new byte[Http2Constants.ConnectionPreface.Length], ct);
            await new Http2FrameCodec(serverStream).ReadFrameAsync(16384, ct); // client SETTINGS
        }

        private static async Task CompleteHandshakeAsync(Stream serverStream, CancellationToken ct)
        {
            await ReadClientPrefaceAsync(serverStream, ct);
            await WriteServerSettingsAsync(serverStream, ct);
        }

        private static async Task TryCompleteHandshakeAsync(Stream serverStream, CancellationToken ct)
        {
            try
            {
                await WriteServerSettingsAsync(serverStream, ct);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                // The client side closed first.
            }
        }

        private static async Task WriteServerSettingsAsync(Stream serverStream, CancellationToken ct)
        {
            var codec = new Http2FrameCodec(serverStream);
            await codec.WriteFrameAsync(SettingsFrame(Http2FrameFlags.None), ct);
            await codec.WriteFrameAsync(SettingsFrame(Http2FrameFlags.Ack), ct);
        }

        private static Http2Frame SettingsFrame(Http2FrameFlags flags) => new Http2Frame
        {
            Type = Http2FrameType.Settings,
            Flags = flags,
            StreamId = 0,
            Payload = Array.Empty<byte>(),
            Length = 0
        };

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer, read, buffer.Length - read, ct);
                if (n == 0)
                    throw new IOException("Unexpected end of stream.");
                read += n;
            }
        }

        private sealed class CountingDisposeStream : Stream
        {
            private readonly Stream _inner;
            private int _disposeCallCount;

            public CountingDisposeStream(Stream inner) => _inner = inner;

            public int DisposeCallCount => Volatile.Read(ref _disposeCallCount);
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Interlocked.Increment(ref _disposeCallCount);
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
