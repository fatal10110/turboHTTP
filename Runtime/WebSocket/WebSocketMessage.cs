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

            if (_returnToPool)
                ByteArrayPool.Return(buffer);
        }

        /// <summary>
        /// Hands the payload over as an array the caller owns and disposes the message. An unpooled buffer of exactly the
        /// payload's size, as a detached copy has, is handed over itself; a pooled or larger one is copied (#948). An
        /// empty array for an empty or disposed message; of racing calls and disposals one claims the buffer.
        /// </summary>
        internal byte[] TakeArray()
        {
            int length = Volatile.Read(ref _length);
            var buffer = Interlocked.Exchange(ref _buffer, null);
            if (buffer == null)
                return Array.Empty<byte>();

            Volatile.Write(ref _length, 0);

            if (!_returnToPool && buffer.Length == length)
                return buffer;

            byte[] payload = length == 0 ? Array.Empty<byte>() : new byte[length];
            Buffer.BlockCopy(buffer, 0, payload, 0, length);
            if (_returnToPool)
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
