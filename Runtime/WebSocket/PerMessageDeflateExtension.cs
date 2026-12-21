#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// RFC 7692 permessage-deflate extension. Inbound messages are inflated with a fresh inflater each
    /// (the offer always asks for <c>server_no_context_takeover</c>); outbound messages end at a sync flush,
    /// so a server may keep its inflater across messages unless <c>client_no_context_takeover</c> is agreed.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public sealed class PerMessageDeflateExtension : IWebSocketLimitAwareExtension
    {
        private static readonly byte[] DeflateTail = new byte[] { 0x00, 0x00, 0xFF, 0xFF };

        // 1 once this runtime's DeflateStream.Flush was seen not to sync-flush (Unity Mono): its
        // messages then end with a final block (#217). Written and read with Volatile.
        private static int s_flushIsNotSyncFlush;

        private readonly PerMessageDeflateOptions _options;
        // Written only before the connection publishes the extension to its receive loop (ApplyMessageLimit).
        private int _maxMessageSize;

        // True for instances created by WebSocketConnectionOptions.WithCompression: the connection sets the
        // decompression limit to its own MaxMessageSize when it creates the extension (#1141).
        private bool _usesConnectionMaxMessageSize;

        private bool _disposed;
        private bool _isNegotiated;
        private bool _clientNoContextTakeover;

        /// <summary>
        /// Test hook: compress messages without client_no_context_takeover with
        /// <see cref="SyncFlushDeflater"/>, as on runtimes whose DeflateStream cannot sync-flush.
        /// </summary>
        internal bool ForceSyncFlushDeflater { get; set; }

        /// <summary>Creates the RFC 7692 permessage-deflate extension (experimental). <paramref name="maxMessageSize"/> bounds each decompressed inbound message; a connection with a smaller MaxMessageSize lowers it to that.</summary>
        public PerMessageDeflateExtension(
            PerMessageDeflateOptions options = null,
            int maxMessageSize = WebSocketConstants.DefaultMaxMessageSize)
        {
            if (maxMessageSize < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxMessageSize),
                    maxMessageSize,
                    "MaxMessageSize must be positive.");
            }

            _options = options ?? PerMessageDeflateOptions.Default;
            _maxMessageSize = maxMessageSize;
        }

        /// <summary>The limit on each decompressed inbound message.</summary>
        internal int MaxMessageSize => _maxMessageSize;

        /// <summary>
        /// The extension <see cref="WebSocketConnectionOptions.WithCompression(PerMessageDeflateOptions)"/> offers: its
        /// limit is the connecting connection's MaxMessageSize, applied by <see cref="ApplyConnectionMaxMessageSize"/>
        /// (the default limit until then).
        /// </summary>
        internal static PerMessageDeflateExtension CreateWithConnectionLimit(PerMessageDeflateOptions options)
        {
            return new PerMessageDeflateExtension(options) { _usesConnectionMaxMessageSize = true };
        }

        /// <summary>
        /// Sets the decompression limit to the connection's effective <paramref name="maxMessageSize"/> for an
        /// instance from <see cref="CreateWithConnectionLimit"/> (#1141). An explicitly constructed limit is kept when
        /// it is smaller and lowered to the connection's otherwise: the connection rejects any larger message anyway,
        /// so inflating past its limit only costs memory (#1095). Called while the connection is connecting, before
        /// the receive loop can use the extension.
        /// </summary>
        internal void ApplyConnectionMaxMessageSize(int maxMessageSize)
        {
            if (maxMessageSize <= 0)
                return;

            if (_usesConnectionMaxMessageSize || maxMessageSize < _maxMessageSize)
                _maxMessageSize = maxMessageSize;
        }

        /// <summary>
        /// Receives the connection's MaxMessageSize, which bounds every decompressed inbound message from then on (an
        /// explicitly constructed smaller limit is kept). The connection calls it while connecting.
        /// </summary>
        void IWebSocketLimitAwareExtension.ApplyMessageLimit(int maxMessageSize)
        {
            ApplyConnectionMaxMessageSize(maxMessageSize);
        }

        /// <inheritdoc />
        public string Name => "permessage-deflate";

        /// <inheritdoc />
        public byte RsvBitMask => 0x40;

        /// <inheritdoc />
        public IReadOnlyList<WebSocketExtensionOffer> BuildOffers()
        {
            ThrowIfDisposed();

            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // The inbound inflater is created per message, so server context takeover cannot be
            // honoured: always ask for server_no_context_takeover (RFC 7692 section 7.1.1.1, #82).
            parameters["server_no_context_takeover"] = null;

            if (_options.ClientNoContextTakeover)
                parameters["client_no_context_takeover"] = null;

            // client_max_window_bits is never offered: DeflateStream always compresses with a 15-bit
            // window, so a smaller client window could not be honoured (RFC 7692 section 7.1.2.2).
            parameters["server_max_window_bits"] = _options.ServerMaxWindowBits.ToString(
                System.Globalization.CultureInfo.InvariantCulture);

            return new[] { new WebSocketExtensionOffer(Name, parameters) };
        }

        /// <inheritdoc />
        public bool AcceptNegotiation(WebSocketExtensionParameters serverParams)
        {
            ThrowIfDisposed();

            if (serverParams == null)
                return false;

            if (!string.Equals(serverParams.ExtensionToken, Name, StringComparison.OrdinalIgnoreCase))
                return false;

            bool serverNoContextTakeover = false;
            bool clientNoContextTakeover = false;
            int serverMaxWindowBits = _options.ServerMaxWindowBits;

            foreach (var parameter in serverParams.Parameters)
            {
                switch (parameter.Key.ToLowerInvariant())
                {
                    case "server_no_context_takeover":
                        if (parameter.Value != null)
                            return false;

                        serverNoContextTakeover = true;
                        break;

                    case "client_no_context_takeover":
                        if (parameter.Value != null)
                            return false;

                        clientNoContextTakeover = true;
                        break;

                    case "server_max_window_bits":
                        if (!TryParseWindowBits(parameter.Value, out serverMaxWindowBits))
                            return false;
                        break;

                    case "client_max_window_bits":
                        // Not offered, so the response must not contain it (RFC 7692 section 7.1.2.2).
                        return false;

                    default:
                        return false;
                }
            }

            // Inbound context takeover is not implemented (a fresh inflater per message), so the server
            // must agree to reset its context after every message (RFC 7692 section 7.1.1.1).
            if (!serverNoContextTakeover)
                return false;

            // Any window up to 15 bits inflates with the 15-bit inflater; only a value above the offer
            // violates RFC 7692 section 7.1.2.1.
            if (serverMaxWindowBits > _options.ServerMaxWindowBits)
                return false;

            _clientNoContextTakeover = clientNoContextTakeover;
            _isNegotiated = true;
            return true;
        }

        /// <inheritdoc />
        public IMemoryOwner<byte> TransformOutbound(
            ReadOnlyMemory<byte> payload,
            WebSocketOpcode opcode,
            out byte rsvBits)
        {
            ThrowIfDisposed();

            rsvBits = 0;

            if (!_isNegotiated)
                return null;

            if (opcode != WebSocketOpcode.Text && opcode != WebSocketOpcode.Binary)
                return null;

            if (payload.Length < _options.CompressionThreshold)
                return null;

            // Without client_no_context_takeover in the agreed parameters the server may inflate all
            // messages with one retained stream (RFC 7692 section 7.2.2), which cannot continue past a
            // final block. Where DeflateStream.Flush cannot end a message without one (Unity Mono, #270),
            // the managed encoder writes it, ending at a sync flush (RFC 7692 section 7.2.1).
            bool finalBlockAllowed = _clientNoContextTakeover;
            bool useSyncFlushDeflater = !finalBlockAllowed
                && (ForceSyncFlushDeflater || Volatile.Read(ref s_flushIsNotSyncFlush) != 0);

            try
            {
                IMemoryOwner<byte> compressedOwner = useSyncFlushDeflater
                    ? null
                    : Compress(payload, finalBlockAllowed);

                // Compress returns null only when this message would need a final block.
                if (compressedOwner == null)
                    compressedOwner = SyncFlushDeflater.Compress(payload.Span, _options.CompressionLevel);

                rsvBits = RsvBitMask;
                return compressedOwner;
            }
            catch (WebSocketException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new WebSocketException(
                    WebSocketError.CompressionFailed,
                    "Failed to compress outgoing message payload.",
                    ex);
            }
        }

        /// <inheritdoc />
        public IMemoryOwner<byte> TransformInbound(
            ReadOnlyMemory<byte> payload,
            WebSocketOpcode opcode,
            byte rsvBits)
        {
            ThrowIfDisposed();

            if (!_isNegotiated)
                return null;

            if (opcode != WebSocketOpcode.Text && opcode != WebSocketOpcode.Binary)
                return null;

            if ((rsvBits & RsvBitMask) == 0)
                return null;

            try
            {
                return Decompress(payload);
            }
            catch (WebSocketException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One clause for every inflater failure (InvalidDataException, IOException and the rest, #1134).
                throw new WebSocketException(
                    WebSocketError.DecompressionFailed,
                    "Failed to decompress incoming message payload.",
                    ex);
            }
        }

        /// <inheritdoc />
        /// <remarks>No state is kept between messages, so there is nothing to clear.</remarks>
        public void Reset()
        {
            // No state is retained between messages: each outbound message gets a fresh encoder (its
            // matches never reach into earlier messages) and each inbound message a fresh inflater.
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _disposed = true;
        }

        private IMemoryOwner<byte> Compress(ReadOnlyMemory<byte> payload, bool finalBlockAllowed)
        {
            using var output = new MemoryStream(payload.Length + 32);
            long syncFlushLength;

            using (var deflate = new DeflateStream(
                output,
                MapCompressionLevel(_options.CompressionLevel),
                leaveOpen: true))
            {
                if (payload.Length > 0)
                {
                    if (MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) && segment.Array != null)
                    {
                        deflate.Write(segment.Array, segment.Offset, segment.Count);
                    }
                    else
                    {
                        deflate.Write(payload.Span);
                    }
                }

                // Sync flush: the data now ends with an empty stored block (00 00 FF FF), RFC 7692
                // section 7.2.1 step 2. Disposing the stream below appends a final block (BFINAL=1).
                deflate.Flush();
                syncFlushLength = output.Length;
            }

            byte[] compressed = output.TryGetBuffer(out ArraySegment<byte> buffer) && buffer.Array != null && buffer.Offset == 0
                ? buffer.Array
                : output.ToArray();

            // The message ends at the sync flush (#217): a server that keeps its LZ77 window across
            // messages (no client_no_context_takeover agreed, RFC 7692 section 7.2.2) inflates every
            // message with one stream and cannot continue past a final block.
            int compressedLength;
            bool appendStoredBlockHeader = false;
            if (HasTail(compressed, (int)syncFlushLength, DeflateTail))
            {
                compressedLength = (int)syncFlushLength - DeflateTail.Length;
            }
            else
            {
                // An empty payload may flush nothing at all, so only data proves the runtime's behaviour.
                if (payload.Length > 0)
                    Volatile.Write(ref s_flushIsNotSyncFlush, 1);
                if (!finalBlockAllowed)
                    return null;

                // The server resets its inflater per message: keep the final block and add the empty
                // stored block RFC 7692 section 7.2.1 step 2 requires, minus its 00 00 FF FF (7.2.3.4).
                compressedLength = (int)output.Length;
                if (HasTail(compressed, compressedLength, DeflateTail))
                    compressedLength -= DeflateTail.Length;
                else
                    appendStoredBlockHeader = true;
            }

            int messageLength = compressedLength + (appendStoredBlockHeader ? 1 : 0);
            var owner = ArrayPoolMemoryOwner<byte>.Rent(messageLength);
            if (compressedLength > 0)
                new ReadOnlyMemory<byte>(compressed, 0, compressedLength).CopyTo(owner.Memory);
            if (appendStoredBlockHeader)
                owner.Memory.Span[compressedLength] = 0x00;

            return owner;
        }

        private IMemoryOwner<byte> Decompress(ReadOnlyMemory<byte> payload)
        {
            int inputLength;
            try
            {
                inputLength = checked(payload.Length + DeflateTail.Length);
            }
            catch (OverflowException ex)
            {
                throw new WebSocketException(
                    WebSocketError.DecompressionFailed,
                    "Compressed payload length overflowed while preparing decompression input.",
                    ex);
            }

            byte[] compressedWithTail = ByteArrayPool.Rent(inputLength);
            byte[] chunk = ByteArrayPool.Rent(16 * 1024);

            try
            {
                payload.CopyTo(new Memory<byte>(compressedWithTail, 0, payload.Length));
                new ReadOnlyMemory<byte>(DeflateTail).CopyTo(
                    new Memory<byte>(compressedWithTail, payload.Length, DeflateTail.Length));

                using var input = new MemoryStream(compressedWithTail, 0, inputLength, writable: false);
                using var inflate = new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
                using var output = new MemoryStream();

                int totalRead = 0;
                while (true)
                {
                    int read = inflate.Read(chunk, 0, chunk.Length);
                    if (read <= 0)
                        break;

                    totalRead = checked(totalRead + read);
                    if (totalRead > _maxMessageSize)
                    {
                        throw new WebSocketException(
                            WebSocketError.DecompressedMessageTooLarge,
                            "Decompressed payload exceeds configured MaxMessageSize.");
                    }

                    output.Write(chunk, 0, read);
                }

                if (!output.TryGetBuffer(out ArraySegment<byte> decompressedSegment) ||
                    decompressedSegment.Array == null)
                {
                    byte[] decompressedFallback = output.ToArray();
                    var fallbackOwner = ArrayPoolMemoryOwner<byte>.Rent(decompressedFallback.Length);
                    if (decompressedFallback.Length > 0)
                    {
                        new ReadOnlyMemory<byte>(decompressedFallback, 0, decompressedFallback.Length)
                            .CopyTo(fallbackOwner.Memory);
                    }

                    return fallbackOwner;
                }

                int decompressedLength = (int)output.Length;
                var owner = ArrayPoolMemoryOwner<byte>.Rent(decompressedLength);
                if (decompressedLength > 0)
                {
                    new ReadOnlyMemory<byte>(
                        decompressedSegment.Array,
                        decompressedSegment.Offset,
                        decompressedLength).CopyTo(owner.Memory);
                }

                return owner;
            }
            finally
            {
                ByteArrayPool.Return(chunk);
                ByteArrayPool.Return(compressedWithTail);
            }
        }

        private static bool HasTail(byte[] buffer, int length, byte[] tail)
        {
            if (buffer == null || tail == null)
                return false;

            if (length < tail.Length)
                return false;

            int start = length - tail.Length;
            for (int i = 0; i < tail.Length; i++)
            {
                if (buffer[start + i] != tail[i])
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Parses a window-bits value: a decimal integer from 8 to 15 written as plain ASCII digits with
        /// no sign, whitespace or leading zero (RFC 7692 section 7.1.2.1, #1098). Anything else is invalid,
        /// whatever the current culture accepts.
        /// </summary>
        private static bool TryParseWindowBits(string value, out int bits)
        {
            bits = 0;
            if (value == null)
                return false;

            if (value.Length == 1 && value[0] >= '8' && value[0] <= '9')
            {
                bits = value[0] - '0';
                return true;
            }

            if (value.Length == 2 && value[0] == '1' && value[1] >= '0' && value[1] <= '5')
            {
                bits = 10 + (value[1] - '0');
                return true;
            }

            return false;
        }

        /// <summary>
        /// The one bucket scheme of <see cref="PerMessageDeflateOptions.CompressionLevel"/> for both outbound
        /// encoders (#1580): 0 = <see cref="CompressionLevel.NoCompression"/>, 1-3 =
        /// <see cref="CompressionLevel.Fastest"/>, 4-9 = <see cref="CompressionLevel.Optimal"/>.
        /// <see cref="DeflateStream"/> takes the bucket as is; the managed sync-flush encoder turns it into
        /// stored blocks or a match-chain length (<see cref="SyncFlushDeflater.MaxChainLength"/>).
        /// </summary>
        internal static CompressionLevel MapCompressionLevel(int level)
        {
            if (level <= 0)
                return CompressionLevel.NoCompression;

            if (level <= 3)
                return CompressionLevel.Fastest;

            return CompressionLevel.Optimal;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PerMessageDeflateExtension));
        }
    }
}
