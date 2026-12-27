using System;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The CONTINUATION accumulation, its limits and its pooled buffer without a connection (#713; RFC 9113
    /// Sections 4.3, 6.10 and 10.5.1). The connection-level effects are in Http2ConnectionTests.HeaderBlock*.
    /// </summary>
    [TestFixture]
    public sealed class Http2HeaderBlockAssemblerTests
    {
        private const int StreamId = 5;
        private const int MaxFrameSize = Http2Constants.DefaultMaxFrameSize;
        private const int MaxBlockBytes = 64 * 1024;

        /// <summary>Late finalizers of earlier tests' undisposed bodies must not shift a pool delta (#582).</summary>
        [SetUp]
        public void DrainFinalizers()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        [Test]
        public void Block_IsJoinedInFrameOrder_WithTheOpeningFramesFlags()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            var opening = Frame(Http2FrameType.Headers, StreamId, new byte[] { 99, 1, 2, 3, 98 });

            Assert.IsTrue(assembler.TryBegin(
                opening, 1, 3, endStream: true, isPushPromise: false, MaxFrameSize, out var overLimit));
            Assert.IsNull(overLimit);
            Append(assembler, 4, 5);
            Append(assembler);
            Append(assembler, 6);

            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6 }, Block(assembler));
            Assert.AreEqual(StreamId, assembler.StreamId);
            Assert.IsTrue(assembler.EndStream);
            Assert.IsFalse(assembler.IsPushPromise);
            assembler.Release();
        }

        [Test]
        public void Release_ClosesTheBlock_AndTheNextOneStartsClean()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            assembler.TryBegin(
                Frame(Http2FrameType.PushPromise, StreamId, new byte[10]), 0, 10,
                endStream: true, isPushPromise: true, MaxFrameSize, out _);
            Assert.IsTrue(assembler.IsPushPromise);

            assembler.Release();

            Assert.AreEqual(0, assembler.StreamId);
            Assert.AreEqual(0, assembler.Length);
            Assert.IsNull(assembler.Bytes);
            Assert.IsFalse(assembler.EndStream);
            Assert.IsFalse(assembler.IsPushPromise);

            Begin(assembler, 7, 8);
            CollectionAssert.AreEqual(new byte[] { 7, 8 }, Block(assembler));
            Assert.IsFalse(assembler.EndStream);
            assembler.Release();
        }

        [Test]
        public void GrownBlock_KeepsItsBytes_AndReturnsEveryBufferOnce()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            var sent = new byte[MaxBlockBytes];
            for (int i = 0; i < sent.Length; i++)
                sent[i] = (byte)(i * 31);

            var before = ByteArrayPool.GetDiagnostics();
            const int chunk = 5000;
            Begin(assembler, sent.Take(chunk).ToArray());
            for (int at = chunk; at < sent.Length; at += chunk)
                Append(assembler, sent.Skip(at).Take(chunk).ToArray());

            CollectionAssert.AreEqual(sent, Block(assembler));
            Assert.AreEqual(before.ActiveCount + 1, ByteArrayPool.GetDiagnostics().ActiveCount, "one buffer is held");

            assembler.Release();
            assembler.Release();

            var after = ByteArrayPool.GetDiagnostics();
            Assert.AreEqual(before.ActiveCount, after.ActiveCount);
            Assert.Greater(after.RentCount - before.RentCount, 1, "the block outgrew its first buffer");
        }

        [Test]
        public void OpenBlock_AdmitsOnlyContinuation()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            Assert.DoesNotThrow(() => assembler.ThrowIfInterruptedBy(Http2FrameType.Data), "no block is open");

            Begin(assembler, 1);
            Assert.DoesNotThrow(() => assembler.ThrowIfInterruptedBy(Http2FrameType.Continuation));
            var ex = Assert.Throws<Http2ProtocolException>(() => assembler.ThrowIfInterruptedBy(Http2FrameType.Data));
            Assert.AreEqual(Http2ErrorCode.ProtocolError, ex.ErrorCode);
            Assert.AreEqual("Expected CONTINUATION for stream 5, got Data", ex.Message);

            assembler.Release();
            Assert.DoesNotThrow(() => assembler.ThrowIfInterruptedBy(Http2FrameType.Data), "the block is closed");
        }

        [Test]
        public void Continuation_WithoutOpenBlock_IsProtocolError()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            AssertAppendFails(assembler, StreamId, "Unexpected CONTINUATION frame");

            Begin(assembler, 1);
            assembler.Release();
            AssertAppendFails(assembler, StreamId, "Unexpected CONTINUATION frame");
        }

        [Test]
        public void Continuation_ForAnotherStream_IsProtocolError()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            Begin(assembler, 1);
            AssertAppendFails(assembler, 7, "CONTINUATION for wrong stream (expected 5, got 7)");
            assembler.Release();
        }

        [Test]
        public void ContinuationCount_IsBounded_EmptyFramesIncluded_PerBlock()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            for (int block = 0; block < 2; block++)
            {
                Begin(assembler, 1);
                for (int i = 0; i < Http2HeaderBlockAssembler.MaxContinuationFrames; i++)
                    Append(assembler);

                Assert.IsFalse(assembler.TryAppend(Continuation(StreamId), MaxFrameSize, out var overLimit));
                Assert.AreEqual("Header block exceeds 128 CONTINUATION frames", overLimit);
                Assert.AreEqual(1, assembler.Length);
                assembler.Release();
            }
        }

        [Test]
        public void ContinuationCount_IsRaised_WhenTheByteLimitNeedsMoreFullFrames()
        {
            // #681: 4 MiB of 16 KiB frames is 256 frames, plus one.
            var assembler = new Http2HeaderBlockAssembler(Http2Connection.MaxHeaderBlockBytesCeiling);
            Begin(assembler, 1);
            for (int i = 0; i < 257; i++)
                Append(assembler);

            Assert.IsFalse(assembler.TryAppend(Continuation(StreamId), MaxFrameSize, out var overLimit));
            Assert.AreEqual("Header block exceeds 257 CONTINUATION frames", overLimit);
            assembler.Release();
        }

        [Test]
        public void ByteLimit_AcceptsTheExactSize_AndBuffersNothingPastIt()
        {
            var assembler = new Http2HeaderBlockAssembler(20000);
            Begin(assembler, new byte[16000]);
            Append(assembler, new byte[4000]);

            Assert.IsFalse(assembler.TryAppend(Continuation(StreamId, 1), MaxFrameSize, out var overLimit));
            Assert.AreEqual("Header block of 20001 bytes exceeds limit 20000", overLimit);
            Assert.AreEqual(20000, assembler.Length);
            assembler.Release();
        }

        [Test]
        public void ByteLimit_NeverBelowOneFrame_AndFollowsTheFrameSizeInForce()
        {
            // A single-frame block that is accepted is also accepted when split; the frame size the peer may
            // use grows when it acknowledges SETTINGS, between two blocks.
            var assembler = new Http2HeaderBlockAssembler(100);
            var frame = Frame(Http2FrameType.Headers, StreamId, new byte[MaxFrameSize + 1]);

            Assert.IsFalse(assembler.TryBegin(frame, 0, MaxFrameSize + 1, false, false, MaxFrameSize, out var overLimit));
            Assert.AreEqual("Header block of 16385 bytes exceeds limit 16384", overLimit);
            Assert.AreEqual(0, assembler.StreamId, "a refused block is not open");
            Assert.IsNull(assembler.Bytes);

            Assert.IsTrue(assembler.TryBegin(frame, 0, MaxFrameSize + 1, false, false, MaxFrameSize * 2, out overLimit));
            Assert.IsNull(overLimit);
            assembler.Release();
        }

#if NETCOREAPP
        [Test]
        public void RepeatedBlocks_AllocateNothing()
        {
            var assembler = new Http2HeaderBlockAssembler(MaxBlockBytes);
            var opening = Frame(Http2FrameType.Headers, StreamId, new byte[3000]);
            var continuation = Frame(Http2FrameType.Continuation, StreamId, new byte[3000]);
            ReceiveBlock(assembler, opening, continuation);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++)
                ReceiveBlock(assembler, opening, continuation);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.AreEqual(0, allocated);
        }

        private static void ReceiveBlock(Http2HeaderBlockAssembler assembler, Http2Frame opening, Http2Frame continuation)
        {
            assembler.TryBegin(opening, 0, opening.Length, false, false, MaxFrameSize, out _);
            for (int i = 0; i < 4; i++)
            {
                assembler.ThrowIfInterruptedBy(continuation.Type);
                assembler.TryAppend(continuation, MaxFrameSize, out _);
            }

            assembler.Release();
        }
#endif

        private static void Begin(Http2HeaderBlockAssembler assembler, params byte[] fragment)
        {
            Assert.IsTrue(assembler.TryBegin(
                Frame(Http2FrameType.Headers, StreamId, fragment), 0, fragment.Length,
                endStream: false, isPushPromise: false, MaxFrameSize, out _));
        }

        private static void Append(Http2HeaderBlockAssembler assembler, params byte[] fragment)
        {
            Assert.IsTrue(assembler.TryAppend(Continuation(StreamId, fragment), MaxFrameSize, out var overLimit), overLimit);
        }

        private static void AssertAppendFails(Http2HeaderBlockAssembler assembler, int streamId, string message)
        {
            var ex = Assert.Throws<Http2ProtocolException>(
                () => assembler.TryAppend(Continuation(streamId, 2), MaxFrameSize, out _));
            Assert.AreEqual(Http2ErrorCode.ProtocolError, ex.ErrorCode);
            Assert.AreEqual(message, ex.Message);
        }

        private static byte[] Block(Http2HeaderBlockAssembler assembler) =>
            assembler.Bytes.Take(assembler.Length).ToArray();

        private static Http2Frame Continuation(int streamId, params byte[] fragment) =>
            Frame(Http2FrameType.Continuation, streamId, fragment);

        private static Http2Frame Frame(Http2FrameType type, int streamId, byte[] payload) =>
            new Http2Frame { Type = type, StreamId = streamId, Payload = payload, Length = payload.Length };
    }
}
