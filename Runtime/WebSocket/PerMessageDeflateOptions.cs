using System;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Configuration for permessage-deflate RFC 7692 behavior.
    /// </summary>
    /// <remarks>
    /// <para>Experimental (Phase 18a advanced WebSocket feature): not yet device-verified on IL2CPP (#104).</para>
    /// <para>By default each message is compressed on its own. Setting <see cref="ClientNoContextTakeover"/> or
    /// <see cref="ServerNoContextTakeover"/> to false allows context takeover in that direction (RFC 7692 section
    /// 7.1.1): when the server's response agrees, a message may refer to the last 32768 bytes of the messages before
    /// it. This pays off for many small messages that resemble each other: 100 JSON updates of about 94 bytes that
    /// differ only in their numbers take 15 bytes each instead of 84. <see cref="CompressionThreshold"/> must be low
    /// enough for them to be compressed at all.</para>
    /// <para>The cost is managed memory that each open connection holds from its first compressed message until it
    /// closes: about 224 KB for the outbound direction and about 37 KB for the inbound one.</para>
    /// <para>With a secure transport, a shared window lets the length of a message reveal whether it repeats earlier
    /// ones (RFC 7692 section 8, the CRIME attack). Do not allow it where one connection carries both secrets and text
    /// an attacker can choose.</para>
    /// </remarks>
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
        /// <param name="clientNoContextTakeover">
        /// True offers <c>client_no_context_takeover</c> and compresses every message on its own. False leaves it out
        /// and keeps the outbound window, unless the response contains the parameter. See
        /// <see cref="ClientNoContextTakeover"/>.
        /// </param>
        /// <param name="serverNoContextTakeover">
        /// True offers <c>server_no_context_takeover</c> and requires it in the response. False leaves it out and
        /// keeps the inbound window, unless the response contains the parameter. See
        /// <see cref="ServerNoContextTakeover"/>.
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
        /// <item><description>The managed sync-flush encoder (used with a kept window, and where
        /// <c>DeflateStream.Flush</c> cannot end a message without a final block, e.g. Unity Mono, and the server
        /// did not agree to <c>client_no_context_takeover</c>):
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

        /// <summary>
        /// Whether <c>client_no_context_takeover</c> is offered (the default). False allows context takeover for
        /// outbound messages (RFC 7692 section 7.1.1.2): unless the response contains the parameter, the connection
        /// keeps about 224 KB for its window, and compresses with the managed encoder on every runtime. That encoder
        /// uses fixed Huffman codes, so large messages that do not resemble earlier ones can come out larger than
        /// without takeover. A <see cref="CompressionLevel"/> of 0 keeps no window.
        /// </summary>
        public bool ClientNoContextTakeover { get; }

        /// <summary>
        /// Whether <c>server_no_context_takeover</c> is offered and required in the response (the default). False
        /// allows context takeover for inbound messages (RFC 7692 section 7.1.1.1): unless the response contains the
        /// parameter, the connection keeps about 37 KB for its window. The size limit holds for each message as
        /// without takeover. A message that fails to decompress fails the connection either way.
        /// </summary>
        public bool ServerNoContextTakeover { get; }

        /// <summary>Outbound messages smaller than this many bytes are sent uncompressed.</summary>
        public int CompressionThreshold { get; }

        /// <summary>A new instance with the default values.</summary>
        public static PerMessageDeflateOptions Default => new PerMessageDeflateOptions();
    }
}
