using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests.Integration
{
    /// <summary>
    /// #1474: <see cref="TlsRecordTap.PeerEnded"/> separates a connection the server ended from one the client failed, so
    /// a reset must count and a failure this side caused must not.
    /// </summary>
    [TestFixture]
    public class TlsRecordTapTests
    {
        [Test]
        public void ReadFails_PeerEnded()
        {
            using var tap = Watching(new FailingStream());

            Assert.Throws<IOException>(() => tap.Read(new byte[8], 0, 8));

            Assert.IsTrue(tap.PeerEnded);
        }

        [Test]
        public void ReadAsyncFails_PeerEnded()
        {
            var inner = new FailingStream();
            using var tap = Watching(inner);

            var read = tap.ReadAsync(new byte[8], 0, 8, CancellationToken.None);
            Assert.IsFalse(tap.PeerEnded);
            inner.PendingRead.SetException(new IOException("reset"));

            AssertAsync.ThrowsAsync<IOException>(() => read);
            Assert.IsTrue(tap.PeerEnded);
        }

        [Test]
        public void WriteFails_PeerEnded()
        {
            using var synchronous = Watching(new FailingStream());
            Assert.Throws<IOException>(() => synchronous.Write(new byte[8], 0, 8));
            Assert.IsTrue(synchronous.PeerEnded);

            using var asynchronous = Watching(new FailingStream());
            AssertAsync.ThrowsAsync<IOException>(() => asynchronous.WriteAsync(new byte[8], 0, 8, CancellationToken.None));
            Assert.IsTrue(asynchronous.PeerEnded);
        }

        [Test]
        public void PendingReadFailsOnLocalDispose_NotPeerEnded()
        {
            var tap = Watching(new FailingStream());

            var read = tap.ReadAsync(new byte[8], 0, 8, CancellationToken.None);
            tap.Dispose();

            AssertAsync.ThrowsAsync<ObjectDisposedException>(() => read);
            Assert.IsFalse(tap.PeerEnded);
        }

        [Test]
        public void ReadCancelledLocally_NotPeerEnded()
        {
            var inner = new FailingStream();
            using var tap = Watching(inner);
            using var cancel = new CancellationTokenSource();

            var read = tap.ReadAsync(new byte[8], 0, 8, cancel.Token);
            cancel.Cancel();
            inner.PendingRead.SetException(new IOException("aborted"));

            AssertAsync.ThrowsAsync<IOException>(() => read);
            Assert.IsFalse(tap.PeerEnded);
        }

        private static TlsRecordTap Watching(Stream inner)
        {
            var tap = new TlsRecordTap(inner);
            tap.WatchFromNow();
            return tap;
        }

        /// <summary>Synchronous calls and writes fail; an asynchronous read stays pending until the test or Dispose fails it.</summary>
        private sealed class FailingStream : MemoryStream
        {
            public readonly TaskCompletionSource<int> PendingRead =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override int Read(byte[] buffer, int offset, int count) => throw new IOException("reset");

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(PendingRead.Task);

            public override void Write(byte[] buffer, int offset, int count) => throw new IOException("reset");

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                throw new IOException("reset");

            protected override void Dispose(bool disposing)
            {
                PendingRead.TrySetException(new ObjectDisposedException(nameof(FailingStream)));
                base.Dispose(disposing);
            }
        }
    }
}
