using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// A connection stream shaped like the socket streams under the HTTP/1.1 reader (SaeaStream,
    /// PollSelectStream): the <see cref="Memory{T}"/> overload is backed by a reusable
    /// <see cref="IValueTaskSource{TResult}"/> and allocates nothing, the array overload is that one plus
    /// <c>AsTask()</c>. Serves a fixed payload, as much per read as was asked for. A read completes at once,
    /// or, with <see cref="Pend"/>, when the test calls <see cref="CompleteRead"/> (inline, on its thread).
    /// </summary>
    internal sealed class ReceiveScriptStream : Stream, IValueTaskSource<int>
    {
        private readonly byte[] _payload;
        private readonly bool _repeat;
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _target;

        /// <param name="payload">The bytes the peer sent.</param>
        /// <param name="repeat">Serve the payload again and again instead of ending the stream after it.</param>
        internal ReceiveScriptStream(byte[] payload, bool repeat = false)
        {
            _payload = payload;
            _repeat = repeat;
        }

        /// <summary>Leave each read pending until <see cref="CompleteRead"/>.</summary>
        internal bool Pend { get; set; }

        /// <summary>Leave a read past the end of the payload pending for ever (an idle peer) instead of returning 0.</summary>
        internal bool PendAtEnd { get; set; }

        internal bool ReadPending { get; private set; }

        /// <summary>Payload bytes delivered so far.</summary>
        internal int Delivered { get; private set; }

        /// <summary>Reads through the array overload, which costs a Task per pending read.</summary>
        internal int ArrayReads { get; private set; }

        /// <summary>Length asked for by each read, when <see cref="RecordReads"/> is set.</summary>
        internal List<int> RequestedLengths { get; } = new List<int>();

        internal bool RecordReads { get; set; } = true;

        internal void CompleteRead()
        {
            ReadPending = false;
            _core.SetResult(Deliver(_target));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (RecordReads)
                RequestedLengths.Add(buffer.Length);

            bool atEnd = !_repeat && Delivered == _payload.Length;
            if (!Pend && !(PendAtEnd && atEnd))
                return new ValueTask<int>(Deliver(buffer));

            _core.Reset();
            _target = buffer;
            ReadPending = true;
            return new ValueTask<int>(this, _core.Version);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArrayReads++;
            return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        private int Deliver(Memory<byte> target)
        {
            if (_repeat && Delivered == _payload.Length)
                Delivered = 0;
            int count = Math.Min(target.Length, _payload.Length - Delivered);
            new ReadOnlySpan<byte>(_payload, Delivered, count).CopyTo(target.Span);
            Delivered += count;
            return count;
        }

        int IValueTaskSource<int>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(
            Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
