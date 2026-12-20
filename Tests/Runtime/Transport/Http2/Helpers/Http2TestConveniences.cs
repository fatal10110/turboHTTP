using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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
        /// Reads one frame and copies its payload into an exact-size array the caller may keep (the
        /// transport reads leases, <see cref="Http2FrameCodec.ReadFrameLeaseAsync"/>, and returns the
        /// pooled payload after dispatch).
        /// </summary>
        public static async Task<Http2Frame> ReadFrameAsync(
            this Http2FrameCodec codec,
            int maxFrameSize,
            CancellationToken ct)
        {
            using (var frameLease = await codec.ReadFrameLeaseAsync(maxFrameSize, ct).ConfigureAwait(false))
            {
                var frame = frameLease.Frame;
                if (frame.Length == 0)
                    return frame;

                var payload = new byte[frame.Length];
                Buffer.BlockCopy(frame.Payload, 0, payload, 0, frame.Length);
                return new Http2Frame
                {
                    Length = frame.Length,
                    Type = frame.Type,
                    Flags = frame.Flags,
                    StreamId = frame.StreamId,
                    Payload = payload
                };
            }
        }

        /// <summary>Decodes a header block into a new list (the transport decodes into a reused one).</summary>
        public static List<(string Name, string Value)> Decode(
            this HpackDecoder decoder,
            byte[] data,
            int offset,
            int length)
        {
            var headers = new List<(string Name, string Value)>();
            decoder.Decode(data, offset, length, headers);
            return headers;
        }

        /// <summary>Decodes a header block into a new list (the transport decodes into a reused one).</summary>
        public static List<(string Name, string Value)> Decode(
            this HpackDecoder decoder,
            ReadOnlyMemory<byte> data,
            int offset,
            int length)
        {
            var headers = new List<(string Name, string Value)>();
            decoder.Decode(data, offset, length, headers);
            return headers;
        }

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
