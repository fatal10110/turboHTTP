#if NETCOREAPP
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using NUnit.Framework;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// What one pending head read allocates (#120), exact on .NET: the stream completes the read inline, so the whole
    /// section runs on the measured thread.
    /// </summary>
    [TestFixture]
    public sealed class HeadReadAllocationTests
    {
        [Test]
        public void PendingHeadRead_AllocatesWhatAPendingBodyReadDoes()
        {
            using var request = new CancellationTokenSource();
            using var stream = new HeldReadStream();

            long body = ThreadAllocations.PerRun(() => ReadOnce(stream, request.Token, inBody: true));
            long head = ThreadAllocations.PerRun(() => ReadOnce(stream, request.Token, inBody: false));

            TestContext.WriteLine("[#120][Allocation] pending body read bytes=" + body + " head read bytes=" + head);
            Assert.AreEqual(body, head, "bytes a pending head read allocates");
        }

        [Test]
        public void PendingHeadRead_AllocatesTheCompletionDelegateOnly()
        {
            using var stream = new HeldReadStream();

            long idle = ThreadAllocations.PerRun(() => new BufferedStreamReader(stream).Dispose());
            long read = ThreadAllocations.PerRun(() => ReadOnce(stream, CancellationToken.None, inBody: false));
            long completionDelegate = ThreadAllocations.PerRun(() => GC.KeepAlive(new Action(stream.Flush)));

            TestContext.WriteLine("[#120][Allocation] pending head read bytes=" + (read - idle));
            Assert.AreEqual(completionDelegate, read - idle, "bytes the wait for the response adds to a reader");
        }

        [Test]
        public void HeadPhase_PendingRead_RegistersNothingItself()
        {
            using var stream = new HeldReadStream();
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            var connection = new PooledConnection(socket, stream, "origin.test", 80, false);

            // A new source per run: it has no registration nodes to reuse, like the source of a request.
            long withoutToken = ThreadAllocations.PerRun(() => ReadInHeadPhase(stream, connection, passToken: false));
            long withToken = ThreadAllocations.PerRun(() => ReadInHeadPhase(stream, connection, passToken: true));

            TestContext.WriteLine("[#120][Allocation] head phase read without token bytes=" + withoutToken +
                " with token bytes=" + withToken);
            Assert.AreEqual(0, withToken - withoutToken, "bytes the token of a head read adds");
        }

        private static void ReadInHeadPhase(HeldReadStream stream, PooledConnection connection, bool passToken)
        {
            using var request = new CancellationTokenSource();
            using var reader = new BufferedStreamReader(stream);
            using var registration = reader.CloseOnCancel(connection, request.Token);
            Read(reader, stream, passToken ? request.Token : CancellationToken.None);
        }

        private static void ReadOnce(HeldReadStream stream, CancellationToken token, bool inBody)
        {
            using var reader = new BufferedStreamReader(stream);
            if (inBody)
                reader.BeginBody();

            Read(reader, stream, token);
        }

        private static void Read(BufferedStreamReader reader, HeldReadStream stream, CancellationToken token)
        {
            var read = reader.EnsureBufferedAsync(token);
            // Not an Assert: a constraint allocates.
            if (read.IsCompleted)
                throw new InvalidOperationException("The read must be pending.");
            stream.Complete(1);
            if (!read.IsCompletedSuccessfully || !read.Result)
                throw new InvalidOperationException("The read must complete inline.");
        }

        /// <summary>One read at a time, pending until <see cref="Complete"/>; allocates nothing of its own.</summary>
        private sealed class HeldReadStream : Stream, IValueTaskSource<int>
        {
            private ManualResetValueTaskSourceCore<int> _read;

            public override bool CanRead => true;
            public override bool CanWrite => false;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            internal void Complete(int count) => _read.SetResult(count);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _read.Reset();
                return new ValueTask<int>(this, _read.Version);
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Flush() { }

            int IValueTaskSource<int>.GetResult(short token) => _read.GetResult(token);
            ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _read.GetStatus(token);
            void IValueTaskSource<int>.OnCompleted(
                Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
                _read.OnCompleted(continuation, state, token, flags);
        }
    }
}
#endif
