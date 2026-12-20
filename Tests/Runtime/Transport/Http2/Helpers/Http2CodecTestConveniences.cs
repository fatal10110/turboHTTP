using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Transport.Http2;

// Declared in TurboHTTP.Tests (not a Helpers namespace) so every test namespace below it resolves these
// extension methods without a using directive.
namespace TurboHTTP.Tests
{
    /// <summary>
    /// Test-only frame and header-block conveniences over the HTTP/2 codecs (#734). They use only Transport
    /// members, so Tools~/h2-interop compiles this file next to the adversarial server, which reaches no
    /// TurboHTTP.Core internals.
    /// </summary>
    internal static class Http2CodecTestConveniences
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

        /// <summary>
        /// Encodes <paramref name="fields"/> with a fresh <see cref="HpackEncoder"/> into an array the caller may
        /// keep, and disposes the encoder, whose output buffer is pooled (an undisposed one stays outstanding, #894).
        /// </summary>
        public static byte[] EncodeHeaderBlock(IReadOnlyList<(string Name, string Value)> fields)
        {
            using (var encoder = new HpackEncoder())
                return encoder.Encode(fields).ToArray();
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
    }
}
