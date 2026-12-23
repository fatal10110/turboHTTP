using System;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary> Defines the type of message payload. </summary>
    public enum WebSocketMessageType
    {
        /// <summary> Text payload (UTF-8). </summary>
        Text = 0,
        /// <summary> Binary payload. </summary>
        Binary = 1
    }

    /// <summary>
    /// Leased incoming message payload. Dispose to return pooled data buffer.
    /// </summary>
    public sealed class WebSocketMessage : IDisposable
    {
        private byte[] _buffer;
        private int _length;
        private readonly bool _returnToPool;

        // Counts the messages that share _buffer (ShareBuffer); null while this message is its only holder.
        private BufferHolders _holders;

        internal WebSocketMessage(
            WebSocketMessageType type,
            byte[] buffer,
            int length,
            string text,
            bool returnToPool = true)
        {
            if (length < 0)
                throw new ArgumentOutOfRangeException(nameof(length), "Length cannot be negative.");
            if (length > 0 && buffer == null)
                throw new ArgumentNullException(nameof(buffer), "Non-empty message requires a payload buffer.");

            Type = type;
            _buffer = buffer;
            _length = length;
            Text = text;
            _returnToPool = returnToPool;
        }

        /// <summary> Gets the payload type (Text or Binary). </summary>
        public WebSocketMessageType Type { get; }

        /// <summary> Gets whether this is a text message. </summary>
        public bool IsText => Type == WebSocketMessageType.Text;

        /// <summary> Gets whether this is a binary message. </summary>
        public bool IsBinary => Type == WebSocketMessageType.Binary;

        /// <summary> Gets the decoded string for text messages. Null for binary messages. </summary>
        public string Text { get; }

        /// <summary> Gets the binary payload data. </summary>
        public ReadOnlyMemory<byte> Data
        {
            get
            {
                var buffer = Volatile.Read(ref _buffer);
                int length = Volatile.Read(ref _length);
                if (buffer == null || length == 0)
                    return ReadOnlyMemory<byte>.Empty;

                return new ReadOnlyMemory<byte>(buffer, 0, length);
            }
        }

        /// <summary>
        /// True when whoever raises <c>OnMessage</c> disposes this message once the handlers returned
        /// (<see cref="WebSocketConnectionOptions.DeliverPooledMessages"/>, #1112): code that needs the payload later
        /// takes its own hold with <see cref="ShareBuffer"/>. Set before the handlers run.
        /// </summary>
        internal bool IsReleasedAfterHandlers { get; set; }

        /// <summary>Payload length in bytes.</summary>
        public int Length => Volatile.Read(ref _length);

        /// <summary>
        /// Returns a pooled payload buffer; the payload is empty afterwards. Safe to call more than once and from
        /// several threads at once: exactly one call claims the buffer and returns it to the pool (#1155).
        /// </summary>
        public void Dispose()
        {
            var buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer == null)
                return;

            Volatile.Write(ref _length, 0);

            if (ReleaseHold() && _returnToPool)
                ByteArrayPool.Return(buffer);
        }

        /// <summary>
        /// A second message over the same buffer, with its own once-only disposal: a pooled buffer goes back when the
        /// last of the messages sharing it is disposed (#1112). Called by an <c>OnMessage</c> handler while it runs. The
        /// buffer is claimed meanwhile, so a dispose racing this call cannot return it. The result is empty when this
        /// message is empty or already disposed.
        /// </summary>
        internal WebSocketMessage ShareBuffer()
        {
            int length = Volatile.Read(ref _length);
            var buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer == null)
            {
                return new WebSocketMessage(Type, buffer: null, length: 0, Text, returnToPool: false)
                {
                    IsReleasedAfterHandlers = IsReleasedAfterHandlers
                };
            }

            try
            {
                var holders = _holders ??= new BufferHolders();
                var shared = new WebSocketMessage(Type, buffer, length, Text, _returnToPool)
                {
                    IsReleasedAfterHandlers = IsReleasedAfterHandlers,
                    _holders = holders
                };
                Interlocked.Increment(ref holders.Count);
                return shared;
            }
            finally
            {
                Volatile.Write(ref _buffer, buffer);
            }
        }

        /// <summary>Gives up this message's hold on the buffer it claimed; true when no other message holds it.</summary>
        private bool ReleaseHold()
        {
            var holders = _holders;
            return holders == null || Interlocked.Decrement(ref holders.Count) == 0;
        }

        private sealed class BufferHolders
        {
            public int Count = 1;
        }

        /// <summary>
        /// Hands the payload over as an array the caller owns and disposes the message. An unpooled buffer of exactly the
        /// payload's size, as a detached copy has, is handed over itself; a pooled or larger one, or one another message
        /// still shares, is copied (#948). An empty array for an empty or disposed message; of racing calls and
        /// disposals one claims the buffer.
        /// </summary>
        internal byte[] TakeArray()
        {
            int length = Volatile.Read(ref _length);
            var buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer == null)
                return Array.Empty<byte>();

            Volatile.Write(ref _length, 0);

            // A pooled buffer is released only after the copy below read it.
            if (!_returnToPool && ReleaseHold() && buffer.Length == length)
                return buffer;

            byte[] payload = length == 0 ? Array.Empty<byte>() : new byte[length];
            Buffer.BlockCopy(buffer, 0, payload, 0, length);
            if (_returnToPool && ReleaseHold())
                ByteArrayPool.Return(buffer);

            return payload;
        }

        /// <summary>Copies <paramref name="source"/> into a message that does not share its pooled buffer, so the copy stays valid after <paramref name="source"/> is disposed.</summary>
        public static WebSocketMessage CreateDetachedCopy(WebSocketMessage source)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            int length = source.Length;
            if (length == 0)
            {
                return new WebSocketMessage(
                    source.Type,
                    buffer: null,
                    length: 0,
                    text: source.IsText ? source.Text : null,
                    returnToPool: false);
            }

            var copy = new byte[length];
            source.Data.CopyTo(copy);
            return new WebSocketMessage(
                source.Type,
                copy,
                length,
                source.IsText ? source.Text : null,
                returnToPool: false);
        }
    }
}
