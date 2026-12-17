using System;
using System.IO;
using System.Net.Security;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// The read path of the BouncyCastle TLS stream against local disposal and stalled writes.
    /// #915: a read pending when the stream is disposed locally fails; only the peer's
    /// close_notify ends the stream with 0 (RFC 8446 section 6.1).
    /// #913: decrypted data and the peer's end of stream are returned without awaiting the
    /// non-cancelable write of the reply the read queued (our close_notify), and that write is
    /// owned until the inner stream is disposed.
    /// </summary>
    [TestFixture]
    public class BouncyCastleTlsStreamDisposeTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        private static readonly byte[] Payload =
            Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello");

        [Test]
        public void ReadAsync_PendingDuringDispose_FailsInsteadOfReturningEndOfStream()
        {
            RunWithServer(BouncyCastleLoopbackServer.DrainUntilClosed, async (provider, port) =>
            {
                var (secure, inner) = await HandshakeAsync(provider, port);
                inner.ArmReadEndsAtDispose();

                var readTask = secure.ReadAsync(new byte[16], 0, 16, CancellationToken.None);
                await AwaitBounded(inner.ReadEntered, "The read must reach the inner stream.");
                Assert.IsFalse(readTask.IsCompleted, "Nothing was received; the read must be pending.");

                secure.Dispose(); // the inner read then ends with 0, like a socket closed locally

                await AwaitBounded(readTask, "The pending read must end once the stream is disposed.");
                await AssertFailedAsDisposedAsync(readTask);
            });
        }

        [Test]
        public void SyncRead_PendingDuringDispose_FailsInsteadOfReturningEndOfStream()
        {
            RunWithServer(BouncyCastleLoopbackServer.DrainUntilClosed, async (provider, port) =>
            {
                var (secure, inner) = await HandshakeAsync(provider, port);
                inner.ArmReadEndsAtDispose();

                // On a worker, so the bound holds even if the read never returns.
                var readTask = Task.Run(() => secure.Read(new byte[16], 0, 16));
                await AwaitBounded(inner.ReadEntered, "The read must reach the inner stream.");
                Assert.IsFalse(readTask.IsCompleted, "Nothing was received; the read must be pending.");

                secure.Dispose();

                await AwaitBounded(readTask, "The pending read must end once the stream is disposed.");
                await AssertFailedAsDisposedAsync(readTask);
            });
        }

        [Test]
        public void ReadAsync_ReturnsDataAndEndOfStream_WhileItsCloseNotifyReplyIsStalled()
        {
            RunWithServer(SendPayloadThenCloseNotify, async (provider, port) =>
            {
                var (secure, inner) = await HandshakeAsync(provider, port);
                inner.ArmWriteStall(); // the peer stopped reading: our close_notify reply never leaves

                var received = new MemoryStream();
                var buffer = new byte[256];
                while (true)
                {
                    var readTask = secure.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None);
                    // Before #913 the read awaited the stalled reply write and never returned.
                    await AwaitBounded(readTask, "The read must not wait for the reply write it queued.");
                    int read = await readTask;
                    if (read == 0)
                        break;
                    received.Write(buffer, 0, read);
                }

                CollectionAssert.AreEqual(Payload, received.ToArray(), "Every decrypted byte must be delivered.");
                Assert.IsTrue(inner.StalledWriteEntered.IsCompleted, "The close_notify reply must have been started.");
                Assert.IsFalse(inner.IsDisposed, "The stalled reply must not close the connection by itself.");

                // The reply flush still holds the record stream: disposal hands it the inner stream,
                // which is disposed (failing the write) at the close_notify bound, exactly once.
                secure.Dispose();
                Assert.IsFalse(inner.IsDisposed, "Dispose must hand the in-flight close_notify reply off, not cut it off.");
                await AwaitBounded(inner.Disposed, "Dispose must end the stalled reply write by disposing the inner stream.");
                secure.Dispose();
                Assert.AreEqual(1, inner.DisposeCalls, "The inner stream must be disposed exactly once.");
            });
        }

        [Test]
        public void ReadAsync_EndsOnCancellation_WhileItsReplyWriteIsStalled()
        {
            RunWithServer(SendPayloadThenCloseNotify, async (provider, port) =>
            {
                var (secure, inner) = await HandshakeAsync(provider, port);
                inner.ArmWriteStall();

                using var cts = new CancellationTokenSource();
                var received = new MemoryStream();
                var readAll = ReadUntilEndOrCanceledAsync(secure, received, cts.Token);

                await AwaitBounded(inner.StalledWriteEntered, "The read must start its close_notify reply.");
                cts.Cancel();

                // Before #913 the read sat in the reply write, which ignores the token.
                await AwaitBounded(readAll, "A canceled read must end while the reply write is stalled.");
                await readAll;
                byte[] bytes = received.ToArray();
                CollectionAssert.AreEqual(
                    new ArraySegment<byte>(Payload, 0, bytes.Length), bytes, "Delivered bytes must be the payload's prefix.");

                secure.Dispose();
                await AwaitBounded(inner.Disposed, "Dispose must end the stalled reply write by disposing the inner stream.");
            });
        }

        [Test]
        public void Dispose_WritesCloseNotify_WhenAnUnfinishedReplyFlushNoLongerHoldsTheGate()
        {
            RunWithServer(BouncyCastleLoopbackServer.DrainUntilClosed, async (provider, port) =>
            {
                var (secure, inner) = await HandshakeAsync(provider, port);

                // The state a reply flush is in after its last queue check and before its task
                // completes: still running, gate released, close_notify not queued when it looked.
                // The test assembly does not reference the BouncyCastle assembly, hence reflection.
                var replyFlush = secure.GetType().GetField("_replyFlush", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(replyFlush, "BouncyCastleTlsStream._replyFlush not found.");
                var unfinished = new TaskCompletionSource<bool>();
                replyFlush.SetValue(secure, unfinished.Task);

                int writesBefore = inner.WriteCalls;
                secure.Dispose();

                // Disposal must take the free gate and write close_notify itself (RFC 8446 section
                // 6.1); relying on the unfinished flush would close the socket without it.
                Assert.Greater(inner.WriteCalls, writesBefore, "Dispose must write close_notify through the free gate.");
                await AwaitBounded(inner.Disposed, "The inner stream must be disposed once close_notify is written.");
                unfinished.TrySetResult(true);
            });
        }

        private static void SendPayloadThenCloseNotify(Stream stream)
        {
            stream.Write(Payload, 0, Payload.Length);
            stream.Flush();
            BouncyCastleLoopbackServer.SendCloseNotify((SslStream)stream);
            BouncyCastleLoopbackServer.DrainUntilClosed(stream);
        }

        private static async Task ReadUntilEndOrCanceledAsync(Stream secure, MemoryStream received, CancellationToken ct)
        {
            var buffer = new byte[256];
            try
            {
                while (true)
                {
                    int read = await secure.ReadAsync(buffer, 0, buffer.Length, ct);
                    if (read == 0)
                        return;
                    received.Write(buffer, 0, read);
                }
            }
            catch (OperationCanceledException)
            {
                // The token ended the read: the outcome this test accepts besides end of stream.
            }
        }

        private static async Task AssertFailedAsDisposedAsync(Task<int> readTask)
        {
            int read;
            try
            {
                read = await readTask;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }

            Assert.Fail(
                $"A read pending at local disposal must fail, not return {read}: " +
                "0 is the peer's close_notify only (RFC 8446 section 6.1).");
        }

        private static void RunWithServer(Action<Stream> handler, Func<ITlsProvider, int, Task> body)
        {
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = BouncyCastleLoopbackServer.TryStartTls(handler);
            if (server == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return;
            }

            AssertAsync.Run(() => body(provider, server.Port));
        }

        private static async Task<(Stream Secure, ControlledStream Inner)> HandshakeAsync(ITlsProvider provider, int port)
        {
            var inner = new ControlledStream(await BouncyCastleLoopbackServer.ConnectAsync(port));
            using var handshakeCts = new CancellationTokenSource(Bound);
            var tls = await provider.WrapAsync(inner, "localhost", Array.Empty<string>(), handshakeCts.Token);
            return (tls.SecureStream, inner);
        }

        private static async Task AwaitBounded(Task task, string because)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Bound));
            Assert.AreSame(task, winner, because);
        }

        /// <summary>
        /// Passes through to the socket until armed. Armed reads never reach the socket and end
        /// with 0 when the stream is disposed (a socket closed locally under a pending receive).
        /// Armed async writes never complete until disposal (a peer that stopped reading).
        /// </summary>
        private sealed class ControlledStream : Stream
        {
            private readonly Stream _inner;
            private readonly TaskCompletionSource<bool> _readEntered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _stalledWrite =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _stalledWriteEntered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<int> _readEnd =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _disposed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly ManualResetEventSlim _disposedSignal = new ManualResetEventSlim(false);
            private int _readsArmed;
            private int _writesArmed;
            private int _disposeCalls;
            private int _writeCalls;

            public ControlledStream(Stream inner)
            {
                _inner = inner;
            }

            public Task ReadEntered => _readEntered.Task;
            public Task StalledWriteEntered => _stalledWriteEntered.Task;
            public Task Disposed => _disposed.Task;
            public bool IsDisposed => _disposed.Task.IsCompleted;
            public int DisposeCalls => Volatile.Read(ref _disposeCalls);
            public int WriteCalls => Volatile.Read(ref _writeCalls);

            public void ArmReadEndsAtDispose() => Volatile.Write(ref _readsArmed, 1);

            public void ArmWriteStall() => Volatile.Write(ref _writesArmed, 1);

            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (Volatile.Read(ref _readsArmed) == 0)
                    return _inner.Read(buffer, offset, count);

                _readEntered.TrySetResult(true);
                // Event-driven: set by Dispose. The bound only keeps a broken test from hanging.
                _disposedSignal.Wait(Bound);
                return 0;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref _readsArmed) == 0)
                    return _inner.ReadAsync(buffer, offset, count, cancellationToken);

                _readEntered.TrySetResult(true);
                return _readEnd.Task;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                Interlocked.Increment(ref _writeCalls);
                if (Volatile.Read(ref _writesArmed) != 0)
                    throw new InvalidOperationException("The test only stalls asynchronous writes.");
                _inner.Write(buffer, offset, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _writeCalls);
                if (Volatile.Read(ref _writesArmed) == 0)
                    return _inner.WriteAsync(buffer, offset, count, cancellationToken);

                _stalledWriteEntered.TrySetResult(true);
                return _stalledWrite.Task;
            }

            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Increment(ref _disposeCalls) == 1)
                {
                    _stalledWrite.TrySetException(new ObjectDisposedException(nameof(ControlledStream)));
                    _readEnd.TrySetResult(0);
                    _disposedSignal.Set();
                    _inner.Dispose();
                    _disposed.TrySetResult(true);
                }
                base.Dispose(disposing);
            }
        }
    }
}
