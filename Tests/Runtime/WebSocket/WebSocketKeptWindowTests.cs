using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1097: permessage-deflate with context takeover (RFC 7692 sections 7.1.1 and 7.2). A window is kept only for a
    /// direction where the options allow it and the response agrees, it never outlives a failed message, and the
    /// size limit still holds for every message.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketKeptWindowTests
    {
        private const int KiB = 1024;
        private const string BothKeep = "permessage-deflate";
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
        private static readonly byte[] Tail = { 0x00, 0x00, 0xFF, 0xFF };

        // The pool counters below are process-wide (#1988).
        [SetUp]
        public void DrainFinalizers()
        {
            PoolLeakCheck.DrainFinalizers();
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void Offer_ContainsOnlyTheParametersTheOptionsAskFor(bool serverNoTakeover, bool clientNoTakeover)
        {
            using var extension = new PerMessageDeflateExtension(new PerMessageDeflateOptions(
                serverNoContextTakeover: serverNoTakeover,
                clientNoContextTakeover: clientNoTakeover));

            var parameters = extension.BuildOffers()[0].Parameters;

            Assert.AreEqual(serverNoTakeover, parameters.ContainsKey("server_no_context_takeover"));
            Assert.AreEqual(clientNoTakeover, parameters.ContainsKey("client_no_context_takeover"));
        }

        [Test]
        public void DefaultOptions_KeepNoWindow_WhateverTheResponse(
            [Values("", "; client_no_context_takeover")] string agreed)
        {
            using var extension = new PerMessageDeflateExtension(new PerMessageDeflateOptions(compressionThreshold: 0));
            Assert.IsTrue(extension.AcceptNegotiation(
                WebSocketExtensionParameters.Parse("permessage-deflate; server_no_context_takeover" + agreed)));

            byte[] first = Compress(extension, JsonLike(0, 500));
            CollectionAssert.AreEqual(first, Compress(extension, JsonLike(0, 500)));
            Inflate(extension, first);
            Assert.IsFalse(extension.HoldsWindow);
        }

        // The server may answer with a parameter that was not offered (RFC 7692 sections 7.1.1.1 and 7.1.1.2).
        [Test]
        public void ResponseWithBothParameters_KeepsNoWindow()
        {
            using var extension = Negotiated(
                "permessage-deflate; server_no_context_takeover; client_no_context_takeover");

            byte[] first = Compress(extension, JsonLike(0, 500));
            CollectionAssert.AreEqual(first, Compress(extension, JsonLike(0, 500)));

            Inflate(extension, HelloAlone);
            AssertInboundFails(extension, HelloAgain);
            Assert.IsFalse(extension.HoldsWindow);
        }

        // RFC 7692 section 7.2.3.2.
        private static readonly byte[] HelloAlone = { 0xF2, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00 };
        private static readonly byte[] HelloAgain = { 0xF2, 0x00, 0x11, 0x00, 0x00 };

        [Test]
        public void Inbound_DecodesTheRfcExamplesInOneWindow()
        {
            using var extension = Negotiated(BothKeep);
            foreach (byte[] wire in new[]
            {
                HelloAlone,
                HelloAgain,
                // 7.2.3.3: a stored block.
                new byte[] { 0x00, 0x05, 0x00, 0xFA, 0xFF, 0x48, 0x65, 0x6C, 0x6C, 0x6F, 0x00 },
                HelloAgain,
                // 7.2.3.4: a final block. The window lives on behind it.
                new byte[] { 0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00, 0x00 },
                HelloAgain,
                // 7.2.3.5: two blocks.
                new byte[] { 0xF2, 0x48, 0x05, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xCA, 0xC9, 0xC9, 0x07, 0x00 },
                HelloAgain,
            })
            {
                Assert.AreEqual("Hello", Encoding.ASCII.GetString(Inflate(extension, wire)));
            }

            // 7.2.3.6, and a payload without any block: empty messages that leave the window alone.
            Assert.AreEqual(0, Inflate(extension, new byte[] { 0x00 }).Length);
            Assert.AreEqual(0, Inflate(extension, new byte[0]).Length);
            Assert.AreEqual("Hello", Encoding.ASCII.GetString(Inflate(extension, HelloAgain)));
        }

        // RFC 7692 section 7.2.1: blocks may follow a final block after padding, in the same message.
        [Test]
        public void Inbound_DecodesBlocksAfterAFinalBlock()
        {
            using var extension = Negotiated(BothKeep);
            var twoFinalBlocks = new byte[]
            {
                0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00,
                0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00,
                0x00,
            };

            Assert.AreEqual("HelloHello", Encoding.ASCII.GetString(Inflate(extension, twoFinalBlocks)));
            Assert.AreEqual("Hello", Encoding.ASCII.GetString(Inflate(extension, HelloAgain)));
        }

        // Three messages of one zlib stream (level 6, sync flush): two with dynamic blocks, then one that is almost
        // only references into the first.
        [Test]
        public void Inbound_DecodesAZlibServerThatKeepsItsWindow()
        {
            using var extension = Negotiated(BothKeep);
            const string first =
                "TJM5bgNRDEPv4trF1y7lOokLd0FaI3fPAgypbsBm+Pj1Xrfnx+3t3G+fX8/3x+/X9/31HwmiGpkrVaTRJldqSK3crtSRSkZcaSCd" +
                "KL/S5N+880qLf7PpK23+zQR9h39TVVCQbMRRWBbdCTQW4vkkKgv5tKsQE7AaCwkBuw5KCwkzlSsT0cNYm4zqjpWEkBZYScnYWmit" +
                "ZExptNbFeIYPuxiPYCgl44yhtsZCd9RWQkYFaishLZO9CSlRWEoJOT7obWedyEFvk3UjyoskpanhgY2UIo6pbFGeRG8jZU6ht5HS" +
                "u9Hbal3JwVRGyhIsZYTspEhOyIxlEiHdqZITUi2xlK+nLAzlZGyhTL4YhTb5YjzUyckoYxjKyThNnZyQVdQpCBlJnULWcdOn0HUl" +
                "B0uFrSuhT7GcNPoUpAylT0FKEwoVi/IkpgpS9lCoIGU2hcqzroRCpazHUUyVpEzDUknIDvqUhEynT0lItz+ffgA=";
            const string second =
                "VJa5EcQwDMRaIinq67+xU3IDOFXgWa+Nhf4TSJIczXwFUW7xmIzSH+vnkGbGZcKCOCNC06upTzYsKP0c0Myg9bVhM4Pae03Fp/ea" +
                "i/3NT/Ec87anwTPTzQNoavS7ivha/cpBa9r9pjPN/r4gmtr9ebbCS27Pu5xLbzskLPltSXsa/z0BNbX+s5v0mv/x6ONcEq9Na+Vv" +
                "K/nJADuhNaWAB7HyS3S3+OiSwBnUJgmcDbApCzzBEF8a6HmILw9UX2qTCDpoTSI4A2hTJlg1dF+Q1VPEyQUVk9Zkg3tFnHTwbhjE" +
                "lw/eWxFfQhhbyMkIuYra5IQ7hZyk8EjUhUd+H0JOWhgl5uSF9wfTm8RwU8zJDDvEnNTQV8zJDXVEneSwF7VJDmcJOtlhTUEnPfQU" +
                "dPJDdVKbBDGK1iSIU2JOhlgp5qSIDjEnR+T9AQ==";
            const string third =
                "Gm14jza8Rxveow3v0Yb3oG14myE8aWSEqL3NkJIrou42Q/IjAA==";

            CollectionAssert.AreEqual(JsonLike(0, 1500), Inflate(extension, Convert.FromBase64String(first)));
            CollectionAssert.AreEqual(JsonLike(100, 1500), Inflate(extension, Convert.FromBase64String(second)));
            CollectionAssert.AreEqual(JsonLike(3, 1500), Inflate(extension, Convert.FromBase64String(third)));
        }

        // A server without client_no_context_takeover inflates everything with one stream (RFC 7692 section 7.2.2).
        // The runtime's own inflater checks the encoder, the extension's inflater the decoder.
        [Test]
        public void ManyMessages_InflateInOneWindow_AndLeakNoBuffer([Values(1, 6)] int level)
        {
            long active = ByteArrayPool.GetDiagnostics().ActiveCount;
            using var extension = Negotiated(BothKeep, level: level);
            using var wire = new MemoryStream();
            using var expected = new MemoryStream();
            int seed = 0;
            foreach (int length in new[]
            {
                5, 5, 0, 1, 2, 3, 700, 32 * KiB - 700, 700, 32 * KiB, 32 * KiB + 1, 9, 100 * KiB, 9, 64 * KiB, 300, 300,
            })
            {
                foreach (byte[] plain in new[] { JsonLike(seed % 3, length), Random(seed++, length), new byte[length] })
                {
                    byte[] compressed = Compress(extension, plain);
                    CollectionAssert.AreEqual(plain, Inflate(extension, compressed), "{0} bytes", length);

                    wire.Write(compressed, 0, compressed.Length);
                    wire.Write(Tail, 0, Tail.Length);
                    expected.Write(plain, 0, plain.Length);
                }
            }

            wire.Position = 0;
            using var inflate = new DeflateStream(wire, CompressionMode.Decompress);
            using var inflated = new MemoryStream();
            inflate.CopyTo(inflated);
            Assert.IsTrue(expected.ToArray().AsSpan().SequenceEqual(inflated.ToArray()));
            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "every rented buffer is returned");
        }

        // The numbers PerMessageDeflateOptions states: 100 updates of about 100 bytes that differ only in numbers.
        [Test]
        public void SmallSimilarMessages_TakeLessThanAThirdWithAKeptWindow()
        {
            using var kept = Negotiated(BothKeep);
            using var alone = Negotiated("permessage-deflate; client_no_context_takeover");
            int plainBytes = 0, keptBytes = 0, aloneBytes = 0;
            for (int i = 0; i < 100; i++)
            {
                byte[] plain = Encoding.ASCII.GetBytes(
                    "{\"type\":\"trade\",\"symbol\":\"BTC-USD\",\"price\":" + (60000 + ((i * 7919) % 997)) +
                    ",\"quantity\":" + ((i * 31) % 89) + ",\"side\":\"buy\",\"sequence\":" + (1000000 + i) + "}");
                plainBytes += plain.Length;
                keptBytes += Compress(kept, plain).Length;
                aloneBytes += Compress(alone, plain).Length;
            }

            TestContext.WriteLine($"[#1097] bytes per message: plain {plainBytes / 100}, alone {aloneBytes / 100}, kept {keptBytes / 100}");
            Assert.Less(keptBytes * 3, aloneBytes);
        }

        [Test]
        public void Outbound_OffsetsNearTheIntLimit_StartANewWindow()
        {
            var window = new SyncFlushDeflater.Window();
            using var receiver = Negotiated(BothKeep);
            byte[] plain = JsonLike(0, 5000);
            window.Position = int.MaxValue - SyncFlushDeflater.MaxDistance - 12000;
            for (int i = 0; i < 6; i++)
            {
                using var compressed = SyncFlushDeflater.Compress(plain, 6, window);
                CollectionAssert.AreEqual(plain, Inflate(receiver, compressed.Memory.ToArray()));
            }

            Assert.AreEqual(4 * plain.Length, window.Position, "started over at the third message");
        }

        // The limit is per message: earlier messages do not count, and a few bytes that copy the window do.
        [Test]
        public void Inbound_LimitHoldsForEveryMessage()
        {
            const int limit = 1000;
            using var sender = Negotiated(BothKeep);
            using var receiver = Negotiated(BothKeep, maxMessageSize: limit);
            byte[] atLimit = JsonLike(0, limit);
            for (int i = 0; i < 5; i++)
                CollectionAssert.AreEqual(atLimit, Inflate(receiver, Compress(sender, atLimit)));

            long active = ByteArrayPool.GetDiagnostics().ActiveCount;
            byte[] tooLarge = Compress(sender, JsonLike(0, limit + 1));
            Assert.Less(tooLarge.Length, 40);
            AssertInboundFails(receiver, tooLarge, WebSocketError.DecompressedMessageTooLarge);
            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "every rented buffer is returned");

            // The window is gone, so nothing decodes any more, not even a message that refers to nothing.
            AssertInboundFails(receiver, HelloAlone);
            Assert.IsFalse(receiver.HoldsWindow);
        }

        private static IEnumerable<TestCaseData> BrokenMessages()
        {
            yield return Broken("ends inside a block", 0xF2, 0x48, 0xCD);
            yield return Broken("ends inside a stored block", 0x00, 0xFF, 0x00, 0x00, 0xFF, 0x48);
            yield return Broken("without the last block's header", 0xF3, 0x48, 0xCD, 0xC9, 0xC9, 0x07, 0x00);
            yield return Broken("reserved block type", 0x06, 0x00);
            yield return Broken("stored length check", 0x00, 0x05, 0x00, 0x00, 0x00, 0x48, 0x65, 0x6C, 0x6C, 0x6F, 0x00);
            yield return Broken("too many dynamic codes", 0xFC, 0xFF, 0xFF, 0xFF);
            yield return Broken("empty code length code", 0x04, 0x00, 0x00, 0x00);
            // A match of length 3 at distance 6, with only the 5 bytes of "Hello" before it.
            yield return Broken("distance past the first message", 0x02, 0x92, 0x00, 0x00);
        }

        private static TestCaseData Broken(string name, params byte[] wire) =>
            new TestCaseData(wire).SetName("Inbound_BrokenMessage_EndsTheWindow(" + name + ")");

        [TestCaseSource(nameof(BrokenMessages))]
        public void Inbound_BrokenMessage_EndsTheWindow(byte[] wire)
        {
            using var extension = Negotiated(BothKeep);
            Inflate(extension, HelloAlone);
            long active = ByteArrayPool.GetDiagnostics().ActiveCount;

            AssertInboundFails(extension, wire);
            AssertInboundFails(extension, HelloAgain);

            Assert.IsFalse(extension.HoldsWindow);
            Assert.AreEqual(active, ByteArrayPool.GetDiagnostics().ActiveCount, "every rented buffer is returned");
        }

        // Damaged input either decodes to something within the limit or fails with the extension's own errors.
        [Test]
        public void Inbound_DamagedMessages_NeverEscapeTheErrorModelOrTheLimit()
        {
            const int limit = 8 * KiB;
            var random = new Random(1097);
            for (int round = 0; round < 3000; round++)
            {
                using var receiver = Negotiated(BothKeep, maxMessageSize: limit);
                Inflate(receiver, HelloAlone);
                byte[] wire = DeflatedByRuntime(JsonLike(round, 200 + (round % 700)));
                for (int i = random.Next(1, 6); i > 0; i--)
                    wire[random.Next(Math.Min(wire.Length, 80))] = (byte)random.Next(256);

                try
                {
                    Assert.LessOrEqual(Inflate(receiver, wire).Length, limit);
                }
                catch (WebSocketException ex)
                {
                    Assert.That(
                        ex.Error,
                        Is.EqualTo(WebSocketError.DecompressionFailed)
                            .Or.EqualTo(WebSocketError.DecompressedMessageTooLarge));

                    // The extension wraps every failure, so a fault inside the decoder shows only here.
                    Assert.That(ex.InnerException, Is.Null.Or.InstanceOf<InvalidDataException>());
                }
            }
        }

        [Test]
        public void ResetAndDispose_DropBothWindows([Values] bool reset)
        {
            var extension = Negotiated(BothKeep);
            Inflate(extension, Compress(extension, JsonLike(0, 500)));
            Assert.IsTrue(extension.HoldsWindow);

            if (reset)
                extension.Reset();
            else
                extension.Dispose();

            Assert.IsFalse(extension.HoldsWindow);
            extension.Dispose();
        }

        // The two directions share no state (IWebSocketExtension).
        [Test]
        public void BothDirections_RunConcurrentlyOnOneInstance()
        {
            using var client = Negotiated(BothKeep);
            using var server = Negotiated(BothKeep);
            byte[] plain = JsonLike(0, 20 * KiB);
            var toClient = new List<byte[]>();
            for (int i = 0; i < 100; i++)
                toClient.Add(Compress(server, plain));

            System.Threading.Tasks.Parallel.Invoke(
                () =>
                {
                    for (int i = 0; i < 100; i++)
                        CollectionAssert.AreEqual(plain, Inflate(server, Compress(client, plain)));
                },
                () =>
                {
                    foreach (byte[] wire in toClient)
                        CollectionAssert.AreEqual(plain, Inflate(client, wire));
                });
        }

        // An ArgumentException from an extension fails only that send (IWebSocketExtension). The server never sees the
        // message, so the next one must not refer to it.
        [Test]
        public void Connection_MessageThatWasNotSent_IsNotReferredToLater()
        {
            AssertAsync.Run(async () =>
            {
                bool fail = false;
                var second = new SecondExtension(() =>
                {
                    if (fail)
                        throw new ArgumentException("Not this message.");
                });
                using var peer = new InMemoryWebSocketPeer
                {
                    HandshakeExtensionsHeader = "permessage-deflate, x-second",
                    AllowedRsvMask = 0x40,
                };
                await using var connection = new WebSocketConnection();
                await connection.ConnectAsync(
                    new Uri("ws://localhost/deflate"),
                    peer,
                    Options().WithExtension(() => second),
                    CancellationToken.None).ConfigureAwait(false);

                using var server = Negotiated(BothKeep);
                byte[] first = JsonLike(0, 500);
                byte[] unsent = Random(1, 500);
                await connection.SendBinaryAsync(first, CancellationToken.None).ConfigureAwait(false);
                fail = true;
                AssertAsync.ThrowsAsync<ArgumentException>(
                    () => connection.SendBinaryAsync(unsent, CancellationToken.None));
                fail = false;
                Assert.AreEqual(WebSocketState.Open, connection.State);
                await connection.SendBinaryAsync(unsent, CancellationToken.None).ConfigureAwait(false);
                await connection.SendBinaryAsync(unsent, CancellationToken.None).ConfigureAwait(false);

                foreach (byte[] plain in new[] { first, unsent, unsent })
                {
                    var frame = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                    CollectionAssert.AreEqual(plain, Inflate(server, frame.Payload));
                }
            });
        }

        // Cancelled between the compression and the first frame byte: the window already holds the message.
        [Test]
        public void Connection_SendCancelledAfterCompression_AbortsTheConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cancel = new CancellationTokenSource();
                PerMessageDeflateExtension extension = null;
                using var peer = new InMemoryWebSocketPeer
                {
                    HandshakeExtensionsHeader = "permessage-deflate, x-second",
                    AllowedRsvMask = 0x40,
                };
                await using var connection = new WebSocketConnection();
                await connection.ConnectAsync(
                    new Uri("ws://localhost/deflate"),
                    peer,
                    Options(created => extension = created).WithExtension(() => new SecondExtension(cancel.Cancel)),
                    CancellationToken.None).ConfigureAwait(false);

                var error = AssertAsync.ThrowsAsync<WebSocketException>(
                    () => connection.SendBinaryAsync(JsonLike(0, 500), cancel.Token));

                Assert.AreEqual(WebSocketError.SendFailed, error.Error);
                Assert.AreEqual(WebSocketState.Closed, connection.State);
                Assert.IsFalse(extension.HoldsWindow);
            });
        }

        [Test]
        public void Connection_MessagesReferToEarlierOnes_AndABrokenOneClosesWith1007()
        {
            AssertAsync.Run(async () =>
            {
                PerMessageDeflateExtension extension = null;
                using var peer = new InMemoryWebSocketPeer { HandshakeExtensionsHeader = BothKeep, AllowedRsvMask = 0x40 };
                await using var connection = new WebSocketConnection();
                await connection.ConnectAsync(
                    new Uri("ws://localhost/deflate"),
                    peer,
                    Options(created => extension = created),
                    CancellationToken.None).ConfigureAwait(false);

                foreach (byte[] wire in new[] { HelloAlone, HelloAgain })
                {
                    await peer.SendRawAsync(ServerFrame(wire)).ConfigureAwait(false);
                    using var message = await connection.ReceiveAsync(CancellationToken.None).ConfigureAwait(false);
                    Assert.AreEqual("Hello", message.Text);
                }

                Assert.IsTrue(extension.HoldsWindow);
                await peer.SendRawAsync(ServerFrame(new byte[] { 0xF2, 0x48, 0xCD })).ConfigureAwait(false);

                var close = await peer.ReadFrameAsync(Guard).ConfigureAwait(false);
                Assert.AreEqual(WebSocketOpcode.Close, close.Opcode);
                Assert.AreEqual(1007, (close.Payload[0] << 8) | close.Payload[1]);

                await connection.DisposeAsync().ConfigureAwait(false);
                Assert.IsFalse(extension.HoldsWindow, "the connection dropped the windows");
            });
        }

#if NETCOREAPP
        // The sizes PerMessageDeflateOptions states, and nothing but the returned owner once the windows exist.
        [Test]
        public void KeptWindows_CostOneAllocationPerConnection()
        {
            byte[] plain = JsonLike(0, 200);
            using var warmUp = Negotiated(BothKeep);
            byte[] wire = Compress(warmUp, plain);
            Inflate(warmUp, wire);

            using var extension = Negotiated(BothKeep);
            long start = GC.GetAllocatedBytesForCurrentThread();
            extension.TransformOutbound(plain, WebSocketOpcode.Text, out _).Dispose();
            long outbound = GC.GetAllocatedBytesForCurrentThread() - start;
            start = GC.GetAllocatedBytesForCurrentThread();
            extension.TransformInbound(wire, WebSocketOpcode.Text, 0x40).Dispose();
            long inbound = GC.GetAllocatedBytesForCurrentThread() - start;

            byte[] again = Compress(extension, plain);
            Inflate(extension, again);
            long outboundWarm = ThreadAllocations.PerRun(
                () => extension.TransformOutbound(plain, WebSocketOpcode.Text, out _).Dispose());
            long inboundWarm = ThreadAllocations.PerRun(
                () => extension.TransformInbound(again, WebSocketOpcode.Text, 0x40).Dispose());

            TestContext.WriteLine(
                $"[#1097] kept window bytes: outbound {outbound}, inbound {inbound}; " +
                $"heap bytes per later message: outbound {outboundWarm}, inbound {inboundWarm}");
            Assert.That(outbound, Is.InRange(200 * KiB, 226 * KiB));
            Assert.That(inbound, Is.InRange(32 * KiB, 38 * KiB));
            Assert.LessOrEqual(outboundWarm, 64);
            Assert.LessOrEqual(inboundWarm, 64);
        }

        // zlib as the server: one DeflateStream for all messages, every level, all block types.
        [Test]
        public void Inbound_AgreesWithTheRuntimesDeflateStream(
            [Values(CompressionLevel.NoCompression, CompressionLevel.Fastest, CompressionLevel.Optimal)] CompressionLevel level)
        {
            using var extension = Negotiated(BothKeep);
            using var output = new MemoryStream();
            using var deflate = new DeflateStream(output, level);
            var random = new Random(7692);
            for (int i = 0; i < 300; i++)
            {
                int length = random.Next(1, i % 20 == 0 ? 90 * KiB : 600);
                byte[] plain = i % 3 == 0 ? Random(i, length) : JsonLike(random.Next(50), length);
                output.SetLength(0);
                deflate.Write(plain, 0, plain.Length);
                deflate.Flush();
                byte[] wire = output.ToArray();
                Assert.IsTrue(wire.AsSpan().EndsWith(Tail));
                CollectionAssert.AreEqual(plain, Inflate(extension, wire.AsSpan(0, wire.Length - Tail.Length).ToArray()));
            }
        }
#endif

        private static WebSocketConnectionOptions Options(Action<PerMessageDeflateExtension> created = null)
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = Guard,
                CloseHandshakeTimeout = TimeSpan.FromMilliseconds(500),
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero,
            }.AllowLoopbackCleartext().WithExtension(() =>
            {
                var extension = new PerMessageDeflateExtension(KeepingOptions(6));
                created?.Invoke(extension);
                return extension;
            });
        }

        private static PerMessageDeflateOptions KeepingOptions(int level) => new PerMessageDeflateOptions(
            compressionLevel: level,
            clientNoContextTakeover: false,
            serverNoContextTakeover: false,
            compressionThreshold: 0);

        private static PerMessageDeflateExtension Negotiated(string agreed, int maxMessageSize = 1024 * KiB, int level = 6)
        {
            var extension = new PerMessageDeflateExtension(KeepingOptions(level), maxMessageSize);
            Assert.IsTrue(extension.AcceptNegotiation(WebSocketExtensionParameters.Parse(agreed)));
            return extension;
        }

        private static byte[] Compress(PerMessageDeflateExtension extension, byte[] plain)
        {
            using var owner = extension.TransformOutbound(plain, WebSocketOpcode.Binary, out byte rsvBits);
            Assert.AreEqual(0x40, rsvBits);
            return owner.Memory.ToArray();
        }

        private static byte[] Inflate(PerMessageDeflateExtension extension, byte[] wire)
        {
            using var owner = extension.TransformInbound(wire, WebSocketOpcode.Binary, 0x40);
            return owner.Memory.ToArray();
        }

        private static void AssertInboundFails(
            PerMessageDeflateExtension extension,
            byte[] wire,
            WebSocketError expected = WebSocketError.DecompressionFailed)
        {
            var error = Assert.Throws<WebSocketException>(() => Inflate(extension, wire));
            Assert.AreEqual(expected, error.Error);
        }

        // One message with a final block, which every runtime's DeflateStream writes.
        private static byte[] DeflatedByRuntime(byte[] plain)
        {
            using var output = new MemoryStream();
            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(plain, 0, plain.Length);
            output.WriteByte(0x00);
            return output.ToArray();
        }

        private static byte[] ServerFrame(byte[] payload)
        {
            Assert.Less(payload.Length, 126, "The test frame uses the 7-bit payload length.");
            var frame = new byte[2 + payload.Length];
            frame[0] = 0x80 | 0x40 | 0x01;
            frame[1] = (byte)payload.Length;
            payload.CopyTo(frame, 2);
            return frame;
        }

        private static byte[] JsonLike(int first, int length)
        {
            var text = new StringBuilder(length + 64);
            for (int i = first; text.Length < length; i++)
                text.Append("{\"id\":").Append(i).Append(",\"price\":").Append((i * 7919) % 10007).Append("},");
            return Encoding.ASCII.GetBytes(text.ToString(0, length));
        }

        private static byte[] Random(int seed, int length)
        {
            var bytes = new byte[length];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        /// <summary>Runs a callback after permessage-deflate compressed a message, and transforms nothing.</summary>
        private sealed class SecondExtension : IWebSocketExtension
        {
            private readonly Action _afterCompression;

            public SecondExtension(Action afterCompression) => _afterCompression = afterCompression;

            public string Name => "x-second";

            public byte RsvBitMask => 0x20;

            public IReadOnlyList<WebSocketExtensionOffer> BuildOffers() =>
                new[] { new WebSocketExtensionOffer(Name, new Dictionary<string, string>()) };

            public bool AcceptNegotiation(WebSocketExtensionParameters serverParams) => true;

            public IMemoryOwner<byte> TransformOutbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, out byte rsvBits)
            {
                rsvBits = 0;
                _afterCompression();
                return null;
            }

            public IMemoryOwner<byte> TransformInbound(ReadOnlyMemory<byte> payload, WebSocketOpcode opcode, byte rsvBits) => null;

            public void Reset()
            {
            }

            public void Dispose()
            {
            }
        }
    }
}
