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
    /// #1095: a third-party extension implementing <see cref="IWebSocketLimitAwareExtension"/> learns the
    /// connection's MaxMessageSize before negotiation, so it bounds inflation while producing the message, and the
    /// connection calls <see cref="IWebSocketExtension.Reset"/> once, after the last transform and right before
    /// Dispose. An explicitly constructed permessage-deflate limit above the connection's is lowered to it.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketExtensionLimitsTests
    {
        private const string ExtensionToken = "x-limit";
        private const int Limit = 4096;
        private const int InflationRatio = 1000;

        private static readonly Uri TestUri = new Uri("ws://localhost/limits");
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [Test]
        public void LimitAwareExtension_GetsMaxMessageSizeBeforeOffers_AndBoundsInflationBeforeThePostCheck()
        {
            AssertAsync.Run(async () =>
            {
                var extension = new RecordingLimitExtension();
                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = ExtensionToken };
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(() => extension), CancellationToken.None)
                        .ConfigureAwait(false);

                    Assert.AreEqual(Limit, extension.AppliedLimit);
                    var events = extension.Snapshot();
                    Assert.AreEqual("limit", events[0], "The limit precedes BuildOffers: " + string.Join(",", events));
                    Assert.AreEqual("offers", events[1]);
                    Assert.AreEqual("accept", events[2]);

                    // 2 bytes inflate to 2000: within the limit, delivered.
                    await peer.SendRawAsync(BuildServerFrame(2)).ConfigureAwait(false);
                    using (var timeout = new CancellationTokenSource(Guard))
                    using (var message = await connection.ReceiveAsync(timeout.Token).ConfigureAwait(false))
                        Assert.AreEqual(2 * InflationRatio, message.Length, "TerminalError: " + connection.TerminalError);

                    // 16 bytes would inflate to 16000: the extension refuses before producing any output.
                    await peer.SendRawAsync(BuildServerFrame(16)).ConfigureAwait(false);
                    await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                        extension.Disposed, Guard, "The failed connection released its extensions.").ConfigureAwait(false);

                    var terminal = connection.TerminalError as WebSocketException;
                    Assert.IsNotNull(terminal, "TerminalError: " + connection.TerminalError);
                    Assert.AreEqual(WebSocketError.DecompressedMessageTooLarge, terminal.Error);
                    Assert.AreEqual(2 * InflationRatio, extension.LargestOutput, "No output past the limit was built.");

                    events = extension.Snapshot();
                    Assert.AreEqual(1, extension.ResetCount);
                    Assert.AreEqual("reset", events[events.Count - 2], string.Join(",", events));
                    Assert.AreEqual("dispose", events[events.Count - 1], string.Join(",", events));
                    Assert.AreEqual("inbound", events[events.Count - 3], "Reset follows the last transform.");
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            });
        }

        [Test]
        public void ThrowingReset_StillDisposesTheExtension()
        {
            AssertAsync.Run(async () =>
            {
                var extension = new RecordingLimitExtension { ThrowOnReset = true };
                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = ExtensionToken };
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(() => extension), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }

                await WebSocketReceiveBackpressureTests.WaitWithTimeout(
                    extension.Disposed, Guard, "Dispose ran after the throwing Reset.").ConfigureAwait(false);
                Assert.AreEqual(1, extension.ResetCount);
            });
        }

        [Test]
        public void UnselectedExtension_GetsTheLimit_AndIsDisposedWithoutReset()
        {
            AssertAsync.Run(async () =>
            {
                var extension = new RecordingLimitExtension();
                using var peer = new InMemoryWebSocketPeer();
                var connection = new WebSocketConnection();
                try
                {
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(() => extension), CancellationToken.None)
                        .ConfigureAwait(false);

                    Assert.AreEqual(Limit, extension.AppliedLimit);
                    Assert.IsTrue(extension.Disposed.IsCompleted, "An unselected extension is disposed at connect.");
                }
                finally
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }

                Assert.AreEqual(0, extension.ResetCount);
            });
        }

        [Test]
        public void ThrowingApplyMessageLimit_FailsTheConnect_AndDisposesEveryCreatedExtension()
        {
            var healthy = new RecordingLimitExtension();
            var failing = new RecordingLimitExtension { ThrowOnApplyLimit = true };
            var options = CreateOptions(() => healthy).WithExtension(() => failing);
            using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = ExtensionToken };
            var connection = new WebSocketConnection();
            try
            {
                AssertAsync.ThrowsInstanceOfAsync<Exception>(
                    () => connection.ConnectAsync(TestUri, peer, options, CancellationToken.None));
            }
            finally
            {
                AssertAsync.Run(() => connection.DisposeAsync().AsTask());
            }

            Assert.IsTrue(healthy.Disposed.IsCompleted, "The extension created before the throw is disposed.");
            Assert.IsTrue(failing.Disposed.IsCompleted, "The extension whose ApplyMessageLimit threw is disposed.");
            Assert.AreEqual(0, healthy.ResetCount);
            Assert.AreEqual(0, failing.ResetCount);
            Assert.AreEqual(0, healthy.Snapshot().FindAll(e => e == "offers").Count, "No negotiation started.");
        }

        [Test]
        public void ExplicitDeflateLimitAboveTheConnectionLimit_IsLoweredToIt()
        {
            var options = new WebSocketConnectionOptions().AllowLoopbackCleartext()
                .WithExtension(() => new PerMessageDeflateExtension(null, maxMessageSize: 1024 * 1024));
            options.MaxMessageSize = Limit;
            options.MaxFrameSize = Limit;

            var extensions = WebSocketConnection.CreateConnectionExtensions(options);
            try
            {
                Assert.AreEqual(1, extensions.Count);
                var deflate = extensions[0] as PerMessageDeflateExtension;
                Assert.IsNotNull(deflate);
                Assert.AreEqual(Limit, deflate.MaxMessageSize);
            }
            finally
            {
                foreach (var extension in extensions)
                    extension.Dispose();
            }
        }

        private static WebSocketConnectionOptions CreateOptions(Func<IWebSocketExtension> factory)
        {
            var options = new WebSocketConnectionOptions
            {
                HandshakeTimeout = Guard,
                CloseHandshakeTimeout = TimeSpan.FromMilliseconds(500),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero,
                MaxMessageSize = Limit,
                MaxFrameSize = Limit,
                FragmentationThreshold = Limit
            }.AllowLoopbackCleartext();
            return options.WithExtension(factory);
        }

        // Unmasked server frame: FIN, RSV2 (the test extension's bit), opcode Binary (RFC 6455 section 5.2).
        private static byte[] BuildServerFrame(int payloadLength)
        {
            var frame = new byte[2 + payloadLength];
            frame[0] = 0x80 | 0x20 | 0x02;
            frame[1] = (byte)payloadLength;
            for (int i = 0; i < payloadLength; i++)
                frame[2 + i] = (byte)('a' + i);
            return frame;
        }

        // A stand-in decompressor: each inbound byte "inflates" to InflationRatio bytes, refused up front when
        // the result would pass the limit the connection applied.
        private sealed class RecordingLimitExtension : IWebSocketLimitAwareExtension
        {
            private readonly object _gate = new object();
            private readonly List<string> _events = new List<string>();
            private readonly TaskCompletionSource<bool> _disposed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _limit;
            private int _largestOutput;
            private int _resetCount;

            public bool ThrowOnReset { get; set; }

            public bool ThrowOnApplyLimit { get; set; }

            public int AppliedLimit => Volatile.Read(ref _limit);

            public int LargestOutput => Volatile.Read(ref _largestOutput);

            public int ResetCount => Volatile.Read(ref _resetCount);

            public Task Disposed => _disposed.Task;

            public string Name => ExtensionToken;

            public byte RsvBitMask => 0x20;

            public List<string> Snapshot()
            {
                lock (_gate)
                    return new List<string>(_events);
            }

            public void ApplyMessageLimit(int maxMessageSize)
            {
                Record("limit");
                Volatile.Write(ref _limit, maxMessageSize);
                if (ThrowOnApplyLimit)
                    throw new InvalidOperationException("ApplyMessageLimit failed.");
            }

            public IReadOnlyList<WebSocketExtensionOffer> BuildOffers()
            {
                Record("offers");
                return new[] { new WebSocketExtensionOffer(ExtensionToken) };
            }

            public bool AcceptNegotiation(WebSocketExtensionParameters serverParams)
            {
                Record("accept");
                return serverParams != null &&
                    string.Equals(serverParams.ExtensionToken, ExtensionToken, StringComparison.OrdinalIgnoreCase);
            }

            public IMemoryOwner<byte> TransformOutbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, out byte rsvBits)
            {
                rsvBits = 0;
                return null;
            }

            public IMemoryOwner<byte> TransformInbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, byte rsvBits)
            {
                Record("inbound");
                long inflated = (long)payload.Length * InflationRatio;
                int limit = Volatile.Read(ref _limit);
                if (limit <= 0 || inflated > limit)
                {
                    throw new WebSocketException(
                        WebSocketError.DecompressedMessageTooLarge,
                        "Inflated payload exceeds the applied limit.");
                }

                Volatile.Write(ref _largestOutput, Math.Max(Volatile.Read(ref _largestOutput), (int)inflated));
                return new ArrayOwner(new byte[inflated]);
            }

            public void Reset()
            {
                Record("reset");
                Interlocked.Increment(ref _resetCount);
                if (ThrowOnReset)
                    throw new InvalidOperationException("Reset failed.");
            }

            public void Dispose()
            {
                Record("dispose");
                _disposed.TrySetResult(true);
            }

            private void Record(string name)
            {
                lock (_gate)
                    _events.Add(name);
            }
        }

        private sealed class ArrayOwner : IMemoryOwner<byte>
        {
            public ArrayOwner(byte[] buffer)
            {
                Memory = buffer;
            }

            public Memory<byte> Memory { get; private set; }

            public void Dispose()
            {
                Memory = Memory<byte>.Empty;
            }
        }
    }
}
