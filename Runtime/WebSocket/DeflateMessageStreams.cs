using System;
using System.IO;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// The input of one message's inflater: the compressed payload followed by the 00 00 FF FF the sender removed
    /// (RFC 7692 section 7.2.2), read without copying the payload into one buffer with it.
    /// </summary>
    /// <remarks>Reused for the messages of one direction of one connection; it holds a payload only between
    /// <see cref="Begin"/> and <see cref="End"/>. Not thread-safe.</remarks>
    internal sealed class DeflatePayloadStream : Stream
    {
        internal static readonly byte[] Tail = { 0x00, 0x00, 0xFF, 0xFF };

        private ReadOnlyMemory<byte> _payload;
        private int _payloadRead;
        private int _tailRead = Tail.Length;

        /// <summary>Starts a message. <paramref name="payload"/> is borrowed until <see cref="End"/>.</summary>
        public void Begin(ReadOnlyMemory<byte> payload)
        {
            _payload = payload;
            _payloadRead = 0;
            _tailRead = 0;
        }

        /// <summary>Forgets the payload: every later read is at the end of the stream.</summary>
        public void End()
        {
            _payload = default;
            _payloadRead = 0;
            _tailRead = Tail.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(new Span<byte>(buffer, offset, count));

        public override int Read(Span<byte> buffer)
        {
            int fromPayload = Math.Min(buffer.Length, _payload.Length - _payloadRead);
            _payload.Span.Slice(_payloadRead, fromPayload).CopyTo(buffer);
            _payloadRead += fromPayload;

            // The tail joins the payload's last bytes, so a small message is still one read.
            buffer = buffer.Slice(fromPayload);
            int fromTail = Math.Min(buffer.Length, Tail.Length - _tailRead);
            new ReadOnlySpan<byte>(Tail, _tailRead, fromTail).CopyTo(buffer);
            _tailRead += fromTail;

            return fromPayload + fromTail;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// The LZ77 window one direction of a connection keeps between messages with context takeover (RFC 7692 section
    /// 7.2): the last 32768 bytes of the messages transformed so far. Not thread-safe.
    /// </summary>
    internal sealed class DeflateHistory
    {
        private readonly byte[] _bytes = new byte[SyncFlushDeflater.MaxDistance];
        private int _length;

        /// <summary>The kept bytes, oldest first; valid until the next <see cref="Append"/>.</summary>
        public ReadOnlySpan<byte> Bytes => new ReadOnlySpan<byte>(_bytes, 0, _length);

        /// <summary>Adds a message's plain bytes and forgets those that are now too far back.</summary>
        public void Append(ReadOnlySpan<byte> message)
        {
            if (message.Length >= _bytes.Length)
                message = message.Slice(message.Length - _bytes.Length);

            int kept = Math.Min(_length, _bytes.Length - message.Length);
            Buffer.BlockCopy(_bytes, _length - kept, _bytes, 0, kept);
            message.CopyTo(new Span<byte>(_bytes, kept, message.Length));
            _length = kept + message.Length;
        }

        /// <summary>Forgets every message.</summary>
        public void Clear() => _length = 0;
    }

    /// <summary>
    /// The output of one message's inflater or deflater: a growing <see cref="ByteArrayPool"/> array that becomes the
    /// message's owner without a copy (<see cref="DetachAsOwner"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="PooledArrayBufferWriter"/> is not used because it stops at 64 MiB, below a MaxMessageSize a caller may
    /// configure, and because <see cref="System.IO.Compression.DeflateStream"/> compresses into a <see cref="Stream"/>.
    /// Reused for the messages of one direction of one connection; it holds an array only between <see cref="Begin"/>
    /// and <see cref="DetachAsOwner"/> or <see cref="Release"/>. Not thread-safe.
    /// </remarks>
    internal sealed class PooledMessageStream : Stream
    {
        /// <summary>The longest byte array the runtimes allocate.</summary>
        internal const int MaxArrayLength = 0x7FFFFFC7;

        private byte[] _array;
        private int _length;
        private int _maxLength;
        private bool _dropWrites;

        /// <summary>Bytes of the current message so far.</summary>
        public int WrittenLength => _length;

        /// <summary>
        /// Starts a message with room for <paramref name="initialCapacity"/> bytes, which can never grow past
        /// <paramref name="maxLength"/> or <see cref="MaxArrayLength"/>.
        /// </summary>
        public void Begin(int initialCapacity, int maxLength)
        {
            Release();
            _maxLength = Math.Min(maxLength, MaxArrayLength);
            _array = ByteArrayPool.Rent(Math.Min(initialCapacity, _maxLength));
        }

        /// <summary>The part of the current array not written yet: empty when it is full or at the maximum length.</summary>
        public ArraySegment<byte> FreeSpace =>
            new ArraySegment<byte>(_array, _length, Math.Min(_array.Length, _maxLength) - _length);

        /// <summary>Bytes the message may still grow by.</summary>
        public int Remaining => _maxLength - _length;

        /// <summary>The current message so far; valid until the next write.</summary>
        public ReadOnlySpan<byte> WrittenSpan => new ReadOnlySpan<byte>(_array, 0, _length);

        /// <summary>
        /// Adds <paramref name="count"/> bytes, each a copy of the one <paramref name="distance"/> (1 to
        /// <see cref="WrittenLength"/>) before it: a DEFLATE match, whose source may overlap what it writes.
        /// </summary>
        public void Repeat(int distance, int count)
        {
            if (count > FreeSpace.Count)
                Grow(count);

            byte[] array = _array;
            int end = _length + count;
            for (int i = _length; i < end; i++)
                array[i] = array[i - distance];
            _length = end;
        }

        /// <summary>Adds the <paramref name="count"/> bytes the caller put at the start of <see cref="FreeSpace"/>.</summary>
        public void Advance(int count)
        {
            if (count < 0 || count > FreeSpace.Count)
                throw new ArgumentOutOfRangeException(nameof(count));

            _length += count;
        }

        /// <summary>Removes <paramref name="tail"/> from the end of the message; false when it does not end with it.</summary>
        public bool TryRemoveTail(ReadOnlySpan<byte> tail)
        {
            if (!new ReadOnlySpan<byte>(_array, 0, _length).EndsWith(tail))
                return false;

            _length -= tail.Length;
            return true;
        }

        /// <summary>The message is complete: ignores what the deflater still writes when it is disposed.</summary>
        public void DropFurtherWrites() => _dropWrites = true;

        /// <summary>Hands the message to the caller, who disposes the owner once.</summary>
        public ArrayPoolMemoryOwner<byte> DetachAsOwner()
        {
            // An empty message keeps no array: Release returns it.
            if (_length == 0)
                return ArrayPoolMemoryOwner<byte>.Rent(0);

            var owner = new ArrayPoolMemoryOwner<byte>(_array, _length);
            _array = null;
            return owner;
        }

        /// <summary>Returns the array unless it was detached, and forgets the message.</summary>
        public void Release()
        {
            byte[] array = _array;
            _array = null;
            _length = 0;
            _maxLength = 0;
            _dropWrites = false;
            if (array != null)
                ByteArrayPool.Return(array);
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(new ReadOnlySpan<byte>(buffer, offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_dropWrites)
                return;

            if (buffer.Length > FreeSpace.Count)
                Grow(buffer.Length);

            buffer.CopyTo(FreeSpace);
            _length += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            if (_dropWrites)
                return;

            if (_length == _array.Length || _length == _maxLength)
                Grow(1);

            _array[_length++] = value;
        }

        private void Grow(int count)
        {
            if (count > _maxLength - _length)
                throw new InvalidOperationException("The message is larger than its buffer may grow.");

            int required = _length + count;
            int capacity = (int)Math.Min(Math.Max(2L * _array.Length, required), _maxLength);
            byte[] larger = ByteArrayPool.Rent(capacity);
            Buffer.BlockCopy(_array, 0, larger, 0, _length);
            ByteArrayPool.Return(_array);
            _array = larger;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
