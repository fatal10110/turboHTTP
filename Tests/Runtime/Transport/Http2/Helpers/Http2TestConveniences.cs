using System;
using System.Collections.Generic;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http2;

// Declared in TurboHTTP.Tests (not a Helpers namespace) so every test namespace below it resolves these
// extension methods without a using directive.
namespace TurboHTTP.Tests
{
    /// <summary>
    /// Test-only conveniences over the HTTP/2 transport (#734): no product path needs them, so they live in
    /// the test assembly and are built on the members the transport itself uses.
    /// </summary>
    internal static class Http2TestConveniences
    {
        /// <summary>
        /// The tunnel connection a request through this proxy would use, or null when it would dial. Built
        /// on the claiming overload: a claim it takes is released at once, so it never holds one. Unlike the
        /// transport's lookup it returns the least-queued connection while another caller holds the claim.
        /// </summary>
        public static Http2Connection GetIfExists(
            this Http2ConnectionManager manager,
            string originHost,
            int originPort,
            string proxyHost,
            int proxyPort)
        {
            var connection = manager.GetIfExists(originHost, originPort, proxyHost, proxyPort, out var extraDial);
            if (extraDial == null)
                return connection;

            manager.ReleaseExtraDial(ref extraDial);
            return null;
        }

        /// <summary>A stream initialised as the stream pool would, without a connection.</summary>
        public static Http2Stream CreateStream(
            int streamId,
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            int initialSendWindowSize,
            int initialRecvWindowSize)
        {
            var stream = new Http2Stream();
            stream.Initialize(
                streamId,
                request,
                handler,
                context,
                initialSendWindowSize,
                initialRecvWindowSize,
                null);
            return stream;
        }

        /// <summary>RFC 7541 Section 5.1 integer encoding through the encoder's own writer.</summary>
        public static void EncodeInteger(int value, int prefixBits, byte prefixByte, List<byte> output)
        {
            using (var writer = new PooledArrayBufferWriter(16))
            {
                HpackEncoder.EncodeInteger(value, prefixBits, prefixByte, writer);
                foreach (byte b in writer.WrittenSpan)
                    output.Add(b);
            }
        }

        /// <summary>RFC 7541 Section 5.1 integer decoding bounded by the whole array.</summary>
        public static int DecodeInteger(byte[] data, ref int offset, int prefixBits)
        {
            return HpackIntegerCodec.Decode(data, ref offset, prefixBits, data.Length);
        }

        /// <summary>RFC 7541 Section 5.2 Huffman encoding through the encoder's own path.</summary>
        public static byte[] HuffmanEncode(byte[] data)
        {
            return HuffmanEncode(data, 0, data.Length);
        }

        /// <summary>RFC 7541 Section 5.2 Huffman encoding through the encoder's own path.</summary>
        public static byte[] HuffmanEncode(byte[] data, int offset, int length)
        {
            var output = new byte[HpackHuffman.GetEncodedLength(data, offset, length)];
            HpackHuffman.EncodeInto(data, offset, length, output, 0);
            return output;
        }
    }
}
