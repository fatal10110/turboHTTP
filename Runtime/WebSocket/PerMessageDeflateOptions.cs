using System;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Configuration for permessage-deflate RFC 7692 behavior.
    /// </summary>
    /// <remarks>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</remarks>
    public sealed class PerMessageDeflateOptions
    {
        /// <summary>
        /// Creates permessage-deflate options.
        /// </summary>
        /// <param name="compressionLevel">
        /// Outbound compression level, 0 (none) to 9 (best). The effort buckets differ by encoder; see
        /// <see cref="CompressionLevel"/>.
        /// </param>
        /// <param name="clientMaxWindowBits">
        /// Must be 15. Outbound compression always uses a 15-bit window, so a smaller client window cannot be
        /// honoured and <c>client_max_window_bits</c> is never offered (RFC 7692 section 7.1.2.2).
        /// </param>
        /// <param name="serverMaxWindowBits">Largest server window offered, 8 to 15 (RFC 7692 section 7.1.2.1).</param>
        /// <param name="clientNoContextTakeover">Offer <c>client_no_context_takeover</c>.</param>
        /// <param name="serverNoContextTakeover">
        /// Must be true. Inbound messages are inflated without context retention, so
        /// <c>server_no_context_takeover</c> is always offered and required in the response
        /// (RFC 7692 section 7.1.1.1).
        /// </param>
        /// <param name="compressionThreshold">Outbound messages smaller than this many bytes are sent uncompressed.</param>
        /// <exception cref="ArgumentOutOfRangeException">A value is out of range or not supported.</exception>
        public PerMessageDeflateOptions(
            int compressionLevel = 6,
            int clientMaxWindowBits = 15,
            int serverMaxWindowBits = 15,
            bool clientNoContextTakeover = true,
            bool serverNoContextTakeover = true,
            int compressionThreshold = 128)
        {
            if (compressionLevel < 0 || compressionLevel > 9)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(compressionLevel),
                    compressionLevel,
                    "CompressionLevel must be in range [0, 9].");
            }

            if (clientMaxWindowBits != 15)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(clientMaxWindowBits),
                    clientMaxWindowBits,
                    "ClientMaxWindowBits must be 15: outbound compression always uses a 15-bit window.");
            }

            if (serverMaxWindowBits < 8 || serverMaxWindowBits > 15)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(serverMaxWindowBits),
                    serverMaxWindowBits,
                    "ServerMaxWindowBits must be in range [8, 15].");
            }

            if (!serverNoContextTakeover)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(serverNoContextTakeover),
                    serverNoContextTakeover,
                    "ServerNoContextTakeover must be true: inbound context takeover is not supported.");
            }

            if (compressionThreshold < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(compressionThreshold),
                    compressionThreshold,
                    "CompressionThreshold must be >= 0.");
            }

            CompressionLevel = compressionLevel;
            ClientMaxWindowBits = clientMaxWindowBits;
            ServerMaxWindowBits = serverMaxWindowBits;
            ClientNoContextTakeover = clientNoContextTakeover;
            ServerNoContextTakeover = serverNoContextTakeover;
            CompressionThreshold = compressionThreshold;
        }

        /// <summary>
        /// Outbound compression level, 0 to 9. Both outbound encoders group the levels into the same three
        /// buckets (#1580): 0 = no compression, 1-3 = fastest, 4-9 = optimal.
        /// <list type="bullet">
        /// <item><description><c>DeflateStream</c> (used when the message may end with a final block, or the
        /// runtime's flush is a sync flush): 0 = <c>NoCompression</c>, 1-3 = <c>Fastest</c>,
        /// 4-9 = <c>Optimal</c>.</description></item>
        /// <item><description>The managed sync-flush encoder (used with context takeover where
        /// <c>DeflateStream.Flush</c> cannot end a message without a final block, e.g. Unity Mono):
        /// 0 = stored blocks only; 1-3 = fixed-Huffman matching with a match-chain length of 8,
        /// 4-9 = a match-chain length of 32.</description></item>
        /// </list>
        /// Levels in one bucket give the same output; the level is the sender's choice and never changes the
        /// wire format (RFC 7692 section 7.2.1).
        /// </summary>
        public int CompressionLevel { get; }

        /// <summary>Always 15: the outbound window size; never offered to the server.</summary>
        public int ClientMaxWindowBits { get; }

        /// <summary>Largest server window offered as <c>server_max_window_bits</c>.</summary>
        public int ServerMaxWindowBits { get; }

        /// <summary>Whether <c>client_no_context_takeover</c> is offered.</summary>
        public bool ClientNoContextTakeover { get; }

        /// <summary>Always true: <c>server_no_context_takeover</c> is always offered and required.</summary>
        public bool ServerNoContextTakeover { get; }

        /// <summary>Outbound messages smaller than this many bytes are sent uncompressed.</summary>
        public int CompressionThreshold { get; }

        /// <summary>A new instance with the default values.</summary>
        public static PerMessageDeflateOptions Default => new PerMessageDeflateOptions();
    }
}
