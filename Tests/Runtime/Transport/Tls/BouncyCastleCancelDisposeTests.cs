using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #905: cancelling a BouncyCastle handshake never runs the inner stream's Dispose on the
    /// thread that calls <see cref="CancellationTokenSource.Cancel()"/>. A socket stream's Dispose
    /// may wait for in-flight completions (SAEA, poll/select), so the inner stream here blocks in
    /// Dispose until the test opens a gate. The inner stream is released once on success, failure,
    /// cancellation and the handshake deadline.
    /// </summary>
    [TestFixture]
    public class BouncyCastleCancelDisposeTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        [Test]
        public void Cancel_DuringHandshake_ReturnsWithoutRunningTheInnerDispose_AndReleasesItOnAPoolThread()
        {
            AssertAsync.Run(async () =>
            {
                var provider = RegisteredProvider();
                using var gate = new ManualResetEventSlim(false);
                var inner = new BlockingDisposeStream(gate, BlockingDisposeStream.Mode.NeverAnswers);
                using var cts = new CancellationTokenSource();
                var wrap = provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token);
                await AwaitBounded(inner.ReadPending, "The handshake must reach a pending read of the inner stream.");

                var cancelReturned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var canceller = new Thread(() =>
                {
                    cts.Cancel();
                    cancelReturned.TrySetResult(true);
                })
                { IsBackground = true, Name = "TurboHTTP test canceller" };
                int cancelThreadId = canceller.ManagedThreadId;
                try
                {
                    canceller.Start();

                    await AwaitBounded(inner.Released, "Cancellation must dispose the inner stream.");
                    Assert.AreNotEqual(cancelThreadId, await inner.Released,
                        "The inner stream's Dispose ran inline on the thread that called Cancel() (#905).");
                    await AwaitBounded(cancelReturned.Task,
                        "Cancel() must return while the inner stream's Dispose is still blocked.");
                }
                finally
                {
                    gate.Set();
                }

                await AwaitBounded(wrap, "The canceled handshake must end once the inner Dispose returns.");
                Assert.IsTrue(wrap.IsCanceled || wrap.Exception?.GetBaseException() is OperationCanceledException,
                    "A caller cancel surfaces as OperationCanceledException, got " + wrap.Exception?.GetBaseException());
                Assert.AreEqual(1, inner.Releases, "The inner stream must be released exactly once.");
            });
        }

        [Test]
        public void Deadline_DuringHandshake_FailsAsTimeout_AndReleasesTheInnerStreamOnce()
        {
            AssertAsync.Run(async () =>
            {
                var provider = RegisteredProvider(handshakeTimeoutMillis: 100);
                using var gate = new ManualResetEventSlim(true);
                var inner = new BlockingDisposeStream(gate, BlockingDisposeStream.Mode.NeverAnswers);
                using var cts = new CancellationTokenSource();
                var wrap = provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token);

                await AwaitBounded(wrap, "The handshake deadline must end a handshake whose peer never answers.");
                var error = wrap.Exception?.GetBaseException();
                Assert.IsInstanceOf<IOException>(error, "A handshake deadline surfaces as IOException.");
                Assert.IsInstanceOf<TimeoutException>(error.InnerException, "The deadline's inner exception is a TimeoutException.");
                Assert.IsTrue(inner.Released.IsCompleted, "The deadline must dispose the inner stream.");
                Assert.AreEqual(1, inner.Releases, "The inner stream must be released exactly once.");
            });
        }

        [Test]
        public void PeerClosesDuringHandshake_Fails_AndReleasesTheInnerStreamOnce()
        {
            AssertAsync.Run(async () =>
            {
                var provider = RegisteredProvider();
                using var gate = new ManualResetEventSlim(true);
                var inner = new BlockingDisposeStream(gate, BlockingDisposeStream.Mode.EndOfStream);
                using var cts = new CancellationTokenSource();
                var wrap = provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token);

                await AwaitBounded(wrap, "A handshake whose peer closed must fail.");
                Assert.IsTrue(wrap.IsFaulted, "A peer that closes during the handshake fails it.");
                Assert.IsNotInstanceOf<OperationCanceledException>(wrap.Exception.GetBaseException(),
                    "Nothing canceled this handshake.");
                Assert.IsTrue(inner.Released.IsCompleted, "A failed handshake must dispose the inner stream.");
                Assert.AreEqual(1, inner.Releases, "The inner stream must be released exactly once.");
            });
        }

        [Test]
        public void CancelAfterHandshake_LeavesTheInnerStreamToTheSecureStream_WhichReleasesItOnce()
        {
            var provider = BouncyCastleLoopbackServer.GetProviderOrFail();
            using var server = BouncyCastleLoopbackServer.TryStartTls(BouncyCastleLoopbackServer.DrainUntilClosed);
            if (server == null)
            {
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");
                return;
            }

            AssertAsync.Run(async () =>
            {
                using var gate = new ManualResetEventSlim(true);
                var inner = new BlockingDisposeStream(gate, BlockingDisposeStream.Mode.PassThrough,
                    await BouncyCastleLoopbackServer.ConnectAsync(server.Port));
                using var cts = new CancellationTokenSource(Bound);
                var tls = await provider.WrapAsync(inner, "localhost", Array.Empty<string>(), cts.Token);

                cts.Cancel();
                Assert.AreEqual(0, inner.Releases, "Cancelling the handshake token after success must not dispose the inner stream.");

                tls.SecureStream.Dispose();
                await AwaitBounded(inner.Released, "Disposing the secure stream must release the inner stream.");
                Assert.AreEqual(1, inner.Releases, "The inner stream must be released exactly once.");
            });
        }

        /// <summary>
        /// The registered BouncyCastle provider, also where it refuses production use (Linux, #934):
        /// these handshakes end before any certificate is verified. A non-default bound is reached
        /// through the internal constructor (the test assembly does not reference the glue).
        /// </summary>
        private static ITlsProvider RegisteredProvider(int handshakeTimeoutMillis = 0)
        {
            var provider = TlsProviderSelector.GetRegisteredProvider(TlsBackend.BouncyCastle);
            if (provider == null)
                throw TestRequirements.BouncyCastleMissing("no BouncyCastle TLS provider is registered.");
            if (handshakeTimeoutMillis == 0)
                return provider;

            var ctor = provider.GetType().GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
            Assert.IsNotNull(ctor, "BouncyCastleTlsProvider(int handshakeTimeoutMillis) is missing.");
            return (ITlsProvider)ctor.Invoke(new object[] { handshakeTimeoutMillis });
        }

        private static async Task AwaitBounded(Task task, string because)
        {
            var winner = await Task.WhenAny(task, Task.Delay(Bound));
            Assert.AreSame(task, winner, because);
        }

        /// <summary>
        /// An inner stream whose Dispose blocks until a gate opens, as a socket stream that waits for
        /// in-flight completions. The first Dispose releases it (records the thread, fails the pending
        /// read); later calls are no-ops, as for a socket stream.
        /// </summary>
        private sealed class BlockingDisposeStream : Stream
        {
            internal enum Mode
            {
                NeverAnswers,
                EndOfStream,
                PassThrough,
            }

            private readonly ManualResetEventSlim _gate;
            private readonly Mode _mode;
            private readonly Stream _inner;
            private readonly TaskCompletionSource<int> _pendingRead =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _readPending =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<int> _released =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _releaseStarted;
            private int _releases;

            public BlockingDisposeStream(ManualResetEventSlim gate, Mode mode, Stream inner = null)
            {
                _gate = gate;
                _mode = mode;
                _inner = inner;
            }

            /// <summary>Completes when the handshake has a read pending that never answers.</summary>
            public Task ReadPending => _readPending.Task;

            /// <summary>Completes with the managed thread id of the releasing Dispose when it starts.</summary>
            public Task<int> Released => _released.Task;

            public int Releases => Volatile.Read(ref _releases);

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
                if (_mode == Mode.PassThrough)
                    return _inner.Read(buffer, offset, count);
                if (_mode == Mode.EndOfStream)
                    return 0;
                throw new NotSupportedException("The handshake reads the inner stream asynchronously.");
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_mode == Mode.PassThrough)
                    return _inner.ReadAsync(buffer, offset, count, cancellationToken);
                if (_mode == Mode.EndOfStream)
                    return Task.FromResult(0);
                _readPending.TrySetResult(true);
                return _pendingRead.Task;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (_mode == Mode.PassThrough)
                    _inner.Write(buffer, offset, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => _mode == Mode.PassThrough ? _inner.WriteAsync(buffer, offset, count, cancellationToken) : Task.CompletedTask;

            public override void Flush() => _inner?.Flush();

            public override Task FlushAsync(CancellationToken cancellationToken)
                => _inner != null ? _inner.FlushAsync(cancellationToken) : Task.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                // Idempotent like a socket stream: only the first call releases.
                if (disposing && Interlocked.Exchange(ref _releaseStarted, 1) == 0)
                {
                    Interlocked.Increment(ref _releases);
                    _released.TrySetResult(Thread.CurrentThread.ManagedThreadId);
                    // Bounded so a regression cannot hang the run; the tests open the gate themselves.
                    _gate.Wait(Bound);
                    _inner?.Dispose();
                    _pendingRead.TrySetException(new ObjectDisposedException(nameof(BlockingDisposeStream)));
                }

                base.Dispose(disposing);
            }
        }
    }
}
