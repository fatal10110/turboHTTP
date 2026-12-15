using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// Deterministic synchronization with the client read loop for tests that drive an
    /// <see cref="Http2Connection"/> through the server side of a <see cref="TestDuplexStream"/> (#893, #895).
    /// </summary>
    internal static class Http2TestSync
    {
        private static int _pingSequence;

        /// <summary>
        /// Sends a PING and reads frames until its ACK. The read loop handles frames in order and answers
        /// the PING after every frame sent before it (RFC 9113 Section 6.7), so on return those frames were
        /// processed. Frames read on the way are discarded.
        /// </summary>
        public static async Task ReadLoopBarrierAsync(Http2FrameCodec serverCodec, CancellationToken ct, int timeoutMs = 5000)
        {
            int sequence = Interlocked.Increment(ref _pingSequence);
            var payload = new byte[] { 0x5B, 0xA2, 0x1E, 0x7D, (byte)(sequence >> 24), (byte)(sequence >> 16), (byte)(sequence >> 8), (byte)sequence };
            await serverCodec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Ping,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = (byte[])payload.Clone(),
                Length = 8
            }, ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            while (true)
            {
                var frame = await serverCodec.ReadFrameAsync(16384, timeout.Token);
                if (frame.Type == Http2FrameType.Ping && frame.HasFlag(Http2FrameFlags.Ack) && frame.Length == 8 &&
                    new ReadOnlySpan<byte>(frame.Payload, 0, 8).SequenceEqual(payload))
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Reads frames until the client's GOAWAY (bounded by <paramref name="timeoutMs"/>) and returns its
        /// error code (RFC 9113 Section 6.8).
        /// </summary>
        public static async Task<uint> ReadGoAwayErrorCodeAsync(Http2FrameCodec serverCodec, int timeoutMs = 5000)
        {
            using var timeout = new CancellationTokenSource(timeoutMs);
            while (true)
            {
                var frame = await serverCodec.ReadFrameAsync(16384, timeout.Token);
                if (frame.Type != Http2FrameType.GoAway)
                    continue;
                if (frame.Length < 8)
                    throw new InvalidOperationException("GOAWAY payload shorter than 8 bytes: " + frame.Length);
                return ((uint)frame.Payload[4] << 24) | ((uint)frame.Payload[5] << 16) |
                       ((uint)frame.Payload[6] << 8) | frame.Payload[7];
            }
        }
    }
}
