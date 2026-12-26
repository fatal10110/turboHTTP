using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The connection disposes every buffer an extension's <see cref="IWebSocketExtension.TransformOutbound"/>
    /// returned exactly once, also when it rejects the RSV bits that came with it (#1133).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketOutboundTransformOwnershipTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/transform-ownership");

        // RSV3 is in neither mask.
        [TestCase((byte)0x20, (byte)0x10, "outside its declared mask")]
        // The mask changes after the negotiation, against the contract, and claims the first extension's bit.
        [TestCase((byte)0x60, (byte)0x40, "overlapping RSV bits")]
        public void RejectedRsvBits_DisposeEveryReturnedBufferOnce(byte secondMask, byte secondBits, string expected)
        {
            AssertAsync.Run(async () =>
            {
                var first = new BufferExtension("x-first", 0x40) { RsvBits = 0x40 };
                var second = new BufferExtension("x-second", 0x20) { RsvBits = secondBits };
                using var peer = CreatePeer();
                using var connection = await ConnectAsync(peer, first, second).ConfigureAwait(false);
                second.RsvBitMask = secondMask;

                WebSocketException error = null;
                try
                {
                    await connection.SendBinaryAsync(new byte[] { 1, 2, 3 }, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (WebSocketException ex)
                {
                    error = ex;
                }

                Assert.IsNotNull(error, "the send must fail");
                Assert.AreEqual(WebSocketError.ProtocolViolation, error.Error);
                StringAssert.Contains(expected, error.Message);
                Assert.AreEqual(1, first.Returned.DisposeCount, "first");
                Assert.AreEqual(1, second.Returned.DisposeCount, "second");
            });
        }

        [Test]
        public void SentMessage_DisposesEveryReturnedBufferOnce()
        {
            AssertAsync.Run(async () =>
            {
                var first = new BufferExtension("x-first", 0x40) { RsvBits = 0x40 };
                var second = new BufferExtension("x-second", 0x20) { RsvBits = 0x20 };
                using var peer = CreatePeer();
                using var connection = await ConnectAsync(peer, first, second).ConfigureAwait(false);

                await connection.SendBinaryAsync(new byte[] { 1, 2, 3 }, CancellationToken.None).ConfigureAwait(false);

                var frame = await peer.ReadFrameAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, frame.Payload);
                Assert.AreEqual(1, first.Returned.DisposeCount, "first");
                Assert.AreEqual(1, second.Returned.DisposeCount, "second");
            });
        }

        private static InMemoryWebSocketPeer CreatePeer()
        {
            return new InMemoryWebSocketPeer
            {
                HandshakeExtensionsHeader = "x-first, x-second",
                AllowedRsvMask = 0x60
            };
        }

        private static async Task<WebSocketConnection> ConnectAsync(
            InMemoryWebSocketPeer peer,
            params BufferExtension[] extensions)
        {
            var options = WebSocketCloseSemanticsTests.CreateOptions();
            var factories = new List<Func<IWebSocketExtension>>();
            foreach (var extension in extensions)
                factories.Add(() => extension);
            options.ExtensionFactories = factories;

            var connection = new WebSocketConnection();
            try
            {
                await connection.ConnectAsync(TestUri, peer, options, CancellationToken.None).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        /// <summary>Returns a copy of each outbound payload in a buffer that counts its disposals.</summary>
        private sealed class BufferExtension : IWebSocketExtension
        {
            public BufferExtension(string name, byte rsvBitMask)
            {
                Name = name;
                RsvBitMask = rsvBitMask;
            }

            public string Name { get; }
            public byte RsvBitMask { get; set; }
            public byte RsvBits { get; set; }
            public CountingOwner Returned { get; private set; }

            public IReadOnlyList<WebSocketExtensionOffer> BuildOffers()
            {
                return new[] { new WebSocketExtensionOffer(Name) };
            }

            public bool AcceptNegotiation(WebSocketExtensionParameters serverParams) => true;

            public IMemoryOwner<byte> TransformOutbound(
                ReadOnlyMemory<byte> payload,
                WebSocketOpcode opcode,
                out byte rsvBits)
            {
                rsvBits = RsvBits;
                Returned = new CountingOwner(payload.ToArray());
                return Returned;
            }

            public IMemoryOwner<byte> TransformInbound(
                ReadOnlyMemory<byte> payload,
                WebSocketOpcode opcode,
                byte rsvBits) => null;

            public void Reset()
            {
            }

            public void Dispose()
            {
            }
        }

        private sealed class CountingOwner : IMemoryOwner<byte>
        {
            private readonly byte[] _buffer;
            private int _disposeCount;

            public CountingOwner(byte[] buffer)
            {
                _buffer = buffer;
            }

            public int DisposeCount => Volatile.Read(ref _disposeCount);

            public Memory<byte> Memory => DisposeCount == 0
                ? _buffer
                : throw new ObjectDisposedException(nameof(CountingOwner));

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
            }
        }
    }
}
