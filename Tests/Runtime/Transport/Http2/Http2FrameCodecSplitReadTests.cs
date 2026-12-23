using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #890: a frame header or payload may arrive in any number of reads (TCP segmentation, RFC 9113 section 4.1).
    /// The duplex here caps every read, so a reader that took a short header read as the whole 9-byte header,
    /// or stopped a payload at the first short read, decodes garbage and fails these tests.
    /// </summary>
    [TestFixture]
    public sealed class Http2FrameCodecSplitReadTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        public enum Schedule
        {
            OneByte,
            Prime7,
            Primes,
            Seeded
        }

        internal static ReadSchedule Create(Schedule schedule)
        {
            switch (schedule)
            {
                case Schedule.OneByte: return ReadSchedule.Fixed(1);
                // 7 + 2 for the 9-byte header: the read ends inside the stream identifier.
                case Schedule.Prime7: return ReadSchedule.Fixed(7);
                case Schedule.Primes: return ReadSchedule.Fixed(2, 3, 5, 7, 11, 13);
                default: return ReadSchedule.Seeded(890, 16);
            }
        }

        [Test]
        public void Schedule_SplitsOneWrittenFrameHeaderAcrossReads([Values(Schedule.OneByte, Schedule.Prime7)] Schedule schedule)
        {
            // The harness itself: one 9-byte write needs more than one read, so a single read is never the header.
            AssertAsync.Run(async () =>
            {
                var duplex = new TestDuplexStream(clientReads: Create(schedule));
                using var server = duplex.ServerStream;
                using var client = duplex.ClientStream;
                await new Http2FrameCodec(server).WriteFrameAsync(
                    Http2FrameType.Ping, Http2FrameFlags.None, 0, new byte[8], CancellationToken.None);

                var header = new byte[9];
                int first = await client.ReadAsync(header, 0, header.Length, CancellationToken.None);
                Assert.AreEqual(schedule == Schedule.OneByte ? 1 : 7, first, "the first read stops at the schedule's size");
                Assert.Less(first, header.Length, "a single read did not deliver the whole frame header");
            }, Bound);
        }

        [Test]
        public void ReadFrameLeaseAsync_EveryFrameType_DecodesUnderSplitReads(
            [Values] Schedule schedule,
            [Values(Http2Constants.FrameHeaderSize, Http2FrameCodec.ConnectionReadBufferBytes)] int readBufferBytes)
        {
            AssertAsync.Run(async () =>
            {
                var duplex = new TestDuplexStream(clientReads: Create(schedule));
                using var server = duplex.ServerStream;
                using var client = duplex.ClientStream;
                var writer = new Http2FrameCodec(server);
                var reader = new Http2FrameCodec(client, readBufferBytes);
                var frames = EveryFrameType();

                foreach (var frame in frames)
                {
                    await writer.WriteFrameAsync(frame.Type, frame.Flags, frame.StreamId,
                        new ReadOnlyMemory<byte>(frame.Payload, 0, frame.Length), CancellationToken.None);
                }

                foreach (var expected in frames)
                {
                    using var lease = await reader.ReadFrameLeaseAsync(Http2Constants.DefaultMaxFrameSize, CancellationToken.None);
                    var actual = lease.Frame;
                    string what = expected.Type + " under " + Create(schedule);
                    Assert.AreEqual(expected.Type, actual.Type, what);
                    Assert.AreEqual(expected.Flags, actual.Flags, what + ": flags");
                    Assert.AreEqual(expected.StreamId, actual.StreamId, what + ": stream id");
                    Assert.AreEqual(expected.Length, actual.Length, what + ": length");
                    for (int i = 0; i < expected.Length; i++)
                    {
                        if (expected.Payload[i] != actual.Payload[i])
                            Assert.Fail(what + ": payload byte " + i + " differs");
                    }
                }
            }, Bound);
        }

        private static List<Http2Frame> EveryFrameType()
        {
            // Payload bytes vary with the type and offset, so a shifted read shows up as a different byte.
            var frames = new List<Http2Frame>
            {
                Frame(Http2FrameType.Data, Http2FrameFlags.EndStream, 1, Http2Constants.DefaultMaxFrameSize),
                Frame(Http2FrameType.Headers, Http2FrameFlags.None, 3, 40),
                Frame(Http2FrameType.Continuation, Http2FrameFlags.EndHeaders, 3, 17),
                Frame(Http2FrameType.Priority, Http2FrameFlags.None, 5, 5),
                Frame(Http2FrameType.RstStream, Http2FrameFlags.None, 7, 4),
                Frame(Http2FrameType.Settings, Http2FrameFlags.None, 0, 12),
                Frame(Http2FrameType.Settings, Http2FrameFlags.Ack, 0, 0),
                Frame(Http2FrameType.PushPromise, Http2FrameFlags.EndHeaders, 1, 23),
                Frame(Http2FrameType.Ping, Http2FrameFlags.Ack, 0, 8),
                Frame(Http2FrameType.GoAway, Http2FrameFlags.None, 0, 8),
                Frame(Http2FrameType.WindowUpdate, Http2FrameFlags.None, 0x7FFFFFFF, 4),
            };
            return frames;
        }

        private static Http2Frame Frame(Http2FrameType type, Http2FrameFlags flags, int streamId, int length)
        {
            var payload = new byte[length];
            for (int i = 0; i < length; i++)
                payload[i] = (byte)((i * 31) + (int)type + 1);
            return new Http2Frame { Type = type, Flags = flags, StreamId = streamId, Payload = payload, Length = length };
        }
    }
}
