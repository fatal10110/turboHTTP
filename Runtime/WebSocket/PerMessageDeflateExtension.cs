#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// RFC 7692 permessage-deflate extension. By default every message is compressed on its own in both
    /// directions. <see cref="PerMessageDeflateOptions"/> can allow context takeover per direction; the extension then
    /// keeps that direction's window until the connection closes.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public sealed class PerMessageDeflateExtension : IWebSocketLimitAwareExtension
    {
        // Smallest first array of a message; it doubles from there.
        private const int MinInitialCapacity = 256;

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
        // Context takeover, agreed per direction (RFC 7692 section 7.1.1); written only by AcceptNegotiation.
        private bool _keepsOutboundWindow;
        private bool _keepsInboundWindow;

        // The kept windows, created with the first message that needs them. Each belongs to its direction like the
        // adapters below, and this extension is their only owner: Reset and Dispose drop them.
        private SyncFlushDeflater.Window _outboundWindow;
        private ContextTakeoverInflater _inboundInflater;
        // The server's window went on past a message this side could not decode, so no later one can be trusted.
        private bool _inboundWindowLost;

        // Adapters around each message's own DeflateStream, reused so a message does not allocate them again. They hold
        // a payload or an array only while one message is transformed, so nothing passes from one message to the next.
        // Each belongs to one direction, whose transforms run one at a time (IWebSocketExtension); the two directions
        // run concurrently and share none of them.
        private readonly PooledMessageStream _outboundCompressed = new PooledMessageStream();
        private readonly DeflatePayloadStream _inboundCompressed = new DeflatePayloadStream();
        private readonly PooledMessageStream _inboundInflated = new PooledMessageStream();
        // One byte read past a full array; DeflateStream.ReadByte allocates it on every call.
        private readonly byte[] _inboundNextByte = new byte[1];

        /// <summary>
        /// Test hook: compress messages without client_no_context_takeover with
        /// <see cref="SyncFlushDeflater"/>, as on runtimes whose DeflateStream cannot sync-flush.
        /// </summary>
        internal bool ForceSyncFlushDeflater { get; set; }

        /// <summary>For tests: true while a window is kept for context takeover.</summary>
        internal bool HoldsWindow => _outboundWindow != null || _inboundInflater != null;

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

            // Without this parameter the server may refer back into earlier messages (RFC 7692 section 7.1.1.1).
            if (_options.ServerNoContextTakeover)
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

            // A server that accepts an offer with the parameter answers with it (RFC 7692 section 7.1.1.1).
            if (_options.ServerNoContextTakeover && !serverNoContextTakeover)
                return false;

            // Any window up to 15 bits inflates with the 15-bit inflater; only a value above the offer
            // violates RFC 7692 section 7.1.2.1.
            if (serverMaxWindowBits > _options.ServerMaxWindowBits)
                return false;

            _clientNoContextTakeover = clientNoContextTakeover;
            _keepsInboundWindow = !serverNoContextTakeover;

            // An offer with client_no_context_takeover said this client keeps no window, whatever the response
            // (RFC 7692 section 7.1.1.2). Stored blocks (level 0) refer to nothing, so they need none.
            _keepsOutboundWindow = !clientNoContextTakeover
                && !_options.ClientNoContextTakeover
                && MapCompressionLevel(_options.CompressionLevel) != CompressionLevel.NoCompression;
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
            // the managed encoder writes it, ending at a sync flush (RFC 7692 section 7.2.1). With context
            // takeover it always does: a kept DeflateStream would be stuck on those runtimes.
            bool finalBlockAllowed = _clientNoContextTakeover;
            bool useSyncFlushDeflater = _keepsOutboundWindow || (!finalBlockAllowed
                && (ForceSyncFlushDeflater || Volatile.Read(ref s_flushIsNotSyncFlush) != 0));

            bool compressed = false;
            try
            {
                if (_keepsOutboundWindow && _outboundWindow == null)
                    _outboundWindow = new SyncFlushDeflater.Window();

                IMemoryOwner<byte> compressedOwner = useSyncFlushDeflater
                    ? null
                    : Compress(payload, finalBlockAllowed);

                // Compress returns null only when this message would need a final block.
                if (compressedOwner == null)
                    compressedOwner = SyncFlushDeflater.Compress(payload.Span, _options.CompressionLevel, _outboundWindow);

                compressed = true;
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
            finally
            {
                if (!compressed)
                    DropOutboundWindow();
            }
        }

        /// <summary>
        /// Forgets the outbound window, so the next message refers to nothing before it, which every server can decode.
        /// The connection calls it, under its message lock, for a message that was transformed but not sent: the
        /// server never saw those bytes, and a later reference to them would decode to something else.
        /// </summary>
        internal void DropOutboundWindow()
        {
            _outboundWindow = null;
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
                return _keepsInboundWindow ? DecompressWithWindow(payload) : Decompress(payload);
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
        /// <remarks>Drops the windows kept for context takeover; nothing else is kept between messages.</remarks>
        public void Reset()
        {
            DropWindows();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _disposed = true;
            DropWindows();
        }

        private void DropWindows()
        {
            DropOutboundWindow();
            _inboundInflater = null;
        }

        private IMemoryOwner<byte> Compress(ReadOnlyMemory<byte> payload, bool finalBlockAllowed)
        {
            PooledMessageStream output = _outboundCompressed;
            try
            {
                // Sized for a message that compresses well, so the array held during the send stays small.
                output.Begin(Math.Max(payload.Length / 4, MinInitialCapacity), PooledMessageStream.MaxArrayLength);
                bool endsAtSyncFlush;

                // A new DeflateStream per message: .NET Standard 2.1 cannot reset one, and a kept one would also keep
                // its LZ77 window (RFC 7692 section 7.1.1.2).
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

                    // The message ends at the sync flush (#217): a server that keeps its LZ77 window across
                    // messages (no client_no_context_takeover agreed, RFC 7692 section 7.2.2) inflates every
                    // message with one stream and cannot continue past a final block.
                    endsAtSyncFlush = output.TryRemoveTail(DeflatePayloadStream.Tail);
                    if (endsAtSyncFlush)
                        output.DropFurtherWrites();
                }

                if (!endsAtSyncFlush)
                {
                    // An empty payload may flush nothing at all, so only data proves the runtime's behaviour.
                    if (payload.Length > 0)
                        Volatile.Write(ref s_flushIsNotSyncFlush, 1);
                    if (!finalBlockAllowed)
                        return null;

                    // The server resets its inflater per message: keep the final block and add the empty
                    // stored block RFC 7692 section 7.2.1 step 2 requires, minus its 00 00 FF FF (7.2.3.4).
                    if (!output.TryRemoveTail(DeflatePayloadStream.Tail))
                        output.WriteByte(0x00);
                }

                return output.DetachAsOwner();
            }
            finally
            {
                output.Release();
            }
        }

        private IMemoryOwner<byte> DecompressWithWindow(ReadOnlyMemory<byte> payload)
        {
            if (_inboundWindowLost)
            {
                throw new WebSocketException(
                    WebSocketError.DecompressionFailed,
                    "An earlier message failed to decompress, and this one may refer to it.");
            }

            _inboundWindowLost = true;
            PooledMessageStream output = _inboundInflated;
            try
            {
                if (_inboundInflater == null)
                    _inboundInflater = new ContextTakeoverInflater();

                output.Begin(Math.Max(payload.Length, MinInitialCapacity), _maxMessageSize);
                _inboundInflater.Inflate(payload.Span, output);
                IMemoryOwner<byte> message = output.DetachAsOwner();
                _inboundWindowLost = false;
                return message;
            }
            finally
            {
                output.Release();
                if (_inboundWindowLost)
                    _inboundInflater = null;
            }
        }

        private IMemoryOwner<byte> Decompress(ReadOnlyMemory<byte> payload)
        {
            int maxMessageSize = _maxMessageSize;
            DeflatePayloadStream input = _inboundCompressed;
            PooledMessageStream output = _inboundInflated;
            try
            {
                input.Begin(payload);
                output.Begin(Math.Max(payload.Length, MinInitialCapacity), maxMessageSize);

                // A new inflater per message: a kept one would let this message refer back into the previous one's
                // bytes, which server_no_context_takeover rules out (RFC 7692 section 7.1.1.1).
                using (var inflate = new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true))
                {
                    while (true)
                    {
                        ArraySegment<byte> free = output.FreeSpace;
                        if (free.Count > 0)
                        {
                            int read = inflate.Read(free.Array, free.Offset, free.Count);
                            if (read <= 0)
                                break;

                            output.Advance(read);
                            continue;
                        }

                        // Full: one more byte tells a message that ends here from one that needs a larger array or
                        // breaks the limit.
                        if (inflate.Read(_inboundNextByte, 0, 1) <= 0)
                            break;

                        if (output.WrittenLength >= maxMessageSize)
                        {
                            throw new WebSocketException(
                                WebSocketError.DecompressedMessageTooLarge,
                                "Decompressed payload exceeds configured MaxMessageSize.");
                        }

                        output.Write(_inboundNextByte, 0, 1);
                    }
                }

                return output.DetachAsOwner();
            }
            finally
            {
                input.End();
                output.Release();
            }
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
