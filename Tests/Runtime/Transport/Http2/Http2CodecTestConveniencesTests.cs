using System;
using System.IO;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #734 moved the frame-object WriteFrameAsync overload and the whole-array SETTINGS parser out of the
    /// Transport assembly into the test helpers. These tests pin the contract the moved code kept, so
    /// tests built on it keep writing and parsing exactly what they did before.
    /// </summary>
    [TestFixture]
    public class Http2CodecTestConveniencesTests
    {
        [Test]
        public void WriteFrameAsync_FrameObject_WritesOnlyLengthBytesOfALargerPayloadBuffer()
        {
            AssertAsync.Run(async () =>
            {
                using (var wire = new MemoryStream())
                {
                    var codec = new Http2FrameCodec(wire);
                    await codec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = Http2FrameFlags.EndStream,
                        StreamId = 3,
                        Payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
                        Length = 3
                    }, default);

                    CollectionAssert.AreEqual(
                        new byte[] { 0, 0, 3, (byte)Http2FrameType.Data, (byte)Http2FrameFlags.EndStream, 0, 0, 0, 3, 1, 2, 3 },
                        wire.ToArray());
                }
            });
        }

        [Test]
        public void WriteFrameAsync_FrameObject_LengthAbovePayload_FaultsWithoutWriting()
        {
            using (var wire = new MemoryStream())
            {
                var codec = new Http2FrameCodec(wire);
                AssertAsync.ThrowsAsync<ArgumentException>(() => codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    StreamId = 0,
                    Payload = new byte[4],
                    Length = 8
                }, default));

                Assert.AreEqual(0, wire.Length, "nothing reaches the wire for a frame whose length exceeds its payload");
            }
        }

        [Test]
        public void ParseSettingsPayload_ParsesTheWholeSerializedClientSettings()
        {
            var options = new Http2Options { MaxFrameSize = Http2Constants.MaxFrameSizeMin * 2 };
            byte[] payload = new Http2Settings(options).SerializeClientSettings();

            var parsed = Http2TestConveniences.ParseSettingsPayload(payload);

            Assert.AreEqual(payload.Length / Http2Constants.SettingEntrySize, parsed.Count);
            CollectionAssert.Contains(parsed, (Http2SettingId.MaxFrameSize, (uint)(Http2Constants.MaxFrameSizeMin * 2)));
        }
    }
}
