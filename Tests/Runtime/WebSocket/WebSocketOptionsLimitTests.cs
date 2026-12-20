using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1143: the received-frame limit is MaxFrameSize clamped to MaxMessageSize, and the outbound
    /// FragmentationThreshold is not validated against the inbound MaxFrameSize.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketOptionsLimitTests
    {
        private const int OneMegabyte = 1024 * 1024;
        private static readonly Uri TestUri = new Uri("ws://localhost/options-limits");

        [Test]
        public void Options_OnlyMaxMessageSizeLowered_ValidatesAndCloneKeepsClamp()
        {
            var options = new WebSocketConnectionOptions { MaxMessageSize = OneMegabyte };

            Assert.DoesNotThrow(options.Validate);
            Assert.AreEqual(OneMegabyte, options.EffectiveMaxFrameSize);

            var clone = options.Clone();
            Assert.AreEqual(options.MaxFrameSize, clone.MaxFrameSize);
            Assert.AreEqual(OneMegabyte, clone.EffectiveMaxFrameSize);
            Assert.DoesNotThrow(clone.Validate);
        }

        [Test]
        public void Options_MaxFrameSizeBelowMaxMessageSize_IsTheEffectiveLimit()
        {
            var options = new WebSocketConnectionOptions { MaxFrameSize = 1024, MaxMessageSize = OneMegabyte };

            Assert.AreEqual(1024, options.EffectiveMaxFrameSize);
            // 1024 * 4096 fragments = 4 MiB >= 1 MiB.
            Assert.DoesNotThrow(options.Validate);

            options.MaxFragmentCount = 512; // 1024 * 512 = 512 KiB < 1 MiB.
            Assert.Throws<ArgumentException>(options.Validate);
        }

        [Test]
        public void Options_FragmentationThresholdAboveMaxFrameSize_Validates()
        {
            var options = new WebSocketConnectionOptions { MaxFrameSize = 1024 };

            Assert.Greater(options.FragmentationThreshold, options.MaxFrameSize);
            Assert.DoesNotThrow(options.Validate);
            Assert.DoesNotThrow(options.Clone().Validate);
        }

        [Test]
        public void Connection_OnlyMaxMessageSizeLowered_ConnectsAndOversizeFrameClosesWith1009()
        {
            AssertAsync.Run(async () =>
            {
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 100);
                options.MaxMessageSize = OneMegabyte;

                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None)
                        .ConfigureAwait(false);

                    // Header only, one byte over MaxMessageSize (and the clamped frame limit).
                    await peer.SendRawAsync(BuildBinaryHeader64(OneMegabyte + 1)).ConfigureAwait(false);

                    var frame = await peer.ReadFrameAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Assert.AreEqual(WebSocketOpcode.Close, frame.Opcode);
                    Assert.AreEqual((int)WebSocketCloseCode.MessageTooBig, (frame.Payload[0] << 8) | frame.Payload[1]);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void Client_FragmentationThresholdAboveMaxFrameSize_SendsOneFrame()
        {
            AssertAsync.Run(async () =>
            {
                var options = WebSocketReceiveBackpressureTests.CreateOptions(capacity: 100);
                options.MaxFrameSize = 1024;
                options.FragmentationThreshold = 8192;

                using var peer = new InMemoryWebSocketPeer();
                await using var client = new WebSocketClient(peer);
                await client.ConnectAsync(TestUri, options, CancellationToken.None).ConfigureAwait(false);

                var payload = new byte[4096];
                payload[0] = 7;
                await client.SendAsync(payload, CancellationToken.None).ConfigureAwait(false);

                // The outbound message is sized by FragmentationThreshold, not by the inbound MaxFrameSize.
                var frame = await peer.ReadFrameAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Binary, frame.Opcode);
                Assert.IsTrue(frame.IsFinal);
                Assert.AreEqual(payload.Length, frame.Payload.Length);
                Assert.AreEqual((byte)7, frame.Payload[0]);
            });
        }

        // Unmasked final binary frame header with a 64-bit extended length (RFC 6455 section 5.2).
        private static byte[] BuildBinaryHeader64(long payloadLength)
        {
            var header = new byte[10];
            header[0] = (byte)(0x80 | (byte)WebSocketOpcode.Binary);
            header[1] = 127;
            for (int i = 0; i < 8; i++)
                header[9 - i] = (byte)(payloadLength >> (8 * i));
            return header;
        }
    }
}
