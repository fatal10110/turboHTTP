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
        /// Reads one frame as the connection's read loop does: the lease and its frame are the codec's own and
        /// valid until the lease is disposed. A read that fails or is cancelled inside a payload loses it.
        /// </summary>
        public static async Task<Http2FrameReadLease> ReadFrameLeaseAsync(
            this Http2FrameCodec codec,
            int maxFrameSize,
            CancellationToken ct)
        {
            try
            {
                Http2FrameReadLease lease;
                while (!codec.TryReadFrame(maxFrameSize, out lease))
                    codec.CompleteRead(await codec.ReadMoreAsync(ct).ConfigureAwait(false));
                return lease;
            }
            catch
            {
                codec.ReleaseReadBuffer();
                throw;
            }
        }

        /// <summary>
        /// Reads one frame and copies it, with its payload in an exact-size array, into a frame the caller may
        /// keep (the transport reuses its frame and returns or hands over the pooled payload).
        /// </summary>
        public static async Task<Http2Frame> ReadFrameAsync(
            this Http2FrameCodec codec,
            int maxFrameSize,
            CancellationToken ct)
        {
            using (var frameLease = await codec.ReadFrameLeaseAsync(maxFrameSize, ct).ConfigureAwait(false))
            {
                var frame = frameLease.Frame;
                var payload = frame.Length == 0 ? Array.Empty<byte>() : new byte[frame.Length];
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
        /// Server side of a handshake: reads the client's SETTINGS ACK. The WINDOW_UPDATE that raises the
        /// connection window comes before it (#406) and is dropped; any other frame throws.
        /// </summary>
        public static async Task ReadClientSettingsAckAsync(this Http2FrameCodec codec, CancellationToken ct)
        {
            while (true)
            {
                var frame = await codec.ReadFrameAsync(16384, ct).ConfigureAwait(false);
                if (frame.Type == Http2FrameType.Settings && frame.HasFlag(Http2FrameFlags.Ack))
                    return;
                if (frame.Type != Http2FrameType.WindowUpdate || frame.StreamId != 0)
                    throw new InvalidOperationException(
                        "Expected the client's SETTINGS ACK, received " + frame.Type + " on stream " + frame.StreamId + ".");
            }
        }

        /// <summary>
        /// Writes <paramref name="frame"/>'s first <see cref="Http2Frame.Length"/> payload bytes through the
        /// transport's typed overload (the transport writes payloads it already holds as memory).
        /// </summary>
        public static async Task WriteFrameAsync(
            this Http2FrameCodec codec,
            Http2Frame frame,
            CancellationToken ct,
            bool flush = true)
        {
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            if (frame.Length < 0)
                throw new ArgumentOutOfRangeException(nameof(frame), frame.Length, "Frame length must be non-negative.");

            var payload = frame.Payload ?? Array.Empty<byte>();
            if (frame.Length > payload.Length)
                throw new ArgumentException("Frame length exceeds payload buffer length.", nameof(frame));

            await codec.WriteFrameAsync(
                    frame.Type,
                    frame.Flags,
                    frame.StreamId,
                    new ReadOnlyMemory<byte>(payload, 0, frame.Length),
                    ct,
                    flush)
                .ConfigureAwait(false);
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
            byte[] block = data.Slice(offset, length).ToArray();
            return decoder.Decode(block, 0, block.Length);
        }
    }
}
