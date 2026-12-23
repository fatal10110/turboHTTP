using System.Runtime.InteropServices;
using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #948: a message hands its payload over as an array the caller owns. Only a pooled or a larger buffer is copied, so
    /// the detached copy <c>OnMessage</c> gets is the only copy of a binary message.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketMessageTakeArrayTests
    {
        private static readonly byte[] Payload = { 1, 2, 3, 4, 5 };

        [Test]
        public void DetachedCopy_HandsOverItsOwnArray_Once()
        {
            var detached = WebSocketMessage.CreateDetachedCopy(Message(Payload, Payload.Length, returnToPool: false));
            Assert.IsTrue(MemoryMarshal.TryGetArray(detached.Data, out var own));

            byte[] taken = detached.TakeArray();

            Assert.AreSame(own.Array, taken);
            CollectionAssert.AreEqual(Payload, taken);
            Assert.AreEqual(0, detached.Length);
            Assert.IsTrue(detached.Data.IsEmpty);
            Assert.AreEqual(0, detached.TakeArray().Length, "a second take");
            detached.Dispose();
            CollectionAssert.AreEqual(Payload, taken, "the taken array outlives the message");
        }

        [Test]
        public void LargerBuffer_IsCopiedToThePayloadsSize()
        {
            var buffer = new byte[] { 1, 2, 3, 4, 5, 99 };

            byte[] taken = Message(buffer, Payload.Length, returnToPool: false).TakeArray();

            Assert.AreNotSame(buffer, taken);
            CollectionAssert.AreEqual(Payload, taken);
        }

        // 16 is a pool bucket, so the pooled buffer has exactly the payload's size and must still be copied.
        [Test]
        public void PooledBuffer_IsCopiedAndReturnedOnce([Values(0, 5, 16)] int length)
        {
            byte[] pooled = ByteArrayPool.Rent(16);
            for (int i = 0; i < pooled.Length; i++)
                pooled[i] = (byte)(i + 1);
            var message = Message(pooled, length, returnToPool: true);

            byte[] taken = message.TakeArray();
            message.Dispose();

            // The pool keeps the last array a thread returned for that thread's next rent.
            byte[] next = ByteArrayPool.Rent(16);
            byte[] afterNext = ByteArrayPool.Rent(16);
            ByteArrayPool.Return(afterNext);
            ByteArrayPool.Return(next);
            Assert.AreSame(pooled, next, "returned");
            Assert.AreNotSame(pooled, afterNext, "returned once");
            Assert.AreNotSame(pooled, taken);
            Assert.AreEqual(length, taken.Length);
            for (int i = 0; i < length; i++)
                Assert.AreEqual(i + 1, taken[i]);
        }

#if NETCOREAPP
        /// <summary>What a binary message costs between the pooled receive buffer and the binary event's array.</summary>
        [Test]
        public void BinaryMessage_IsCopiedOnce_NotTwice()
        {
            const int length = 64 * 1024;
            var received = Message(new byte[length], length, returnToPool: false);

            long before = ThreadAllocations.PerRun(() =>
                _ = WebSocketMessage.CreateDetachedCopy(received).Data.ToArray());
            long after = ThreadAllocations.PerRun(() =>
                _ = WebSocketMessage.CreateDetachedCopy(received).TakeArray());

            TestContext.WriteLine($"[#948] {length} byte message: {after} heap bytes, {before} with the second copy");
            Assert.GreaterOrEqual(before, 2 * length, "Test premise: the old path made two copies.");
            Assert.GreaterOrEqual(after, length);
            Assert.Less(after, length + 256);
        }
#endif

        private static WebSocketMessage Message(byte[] buffer, int length, bool returnToPool)
        {
            return new WebSocketMessage(WebSocketMessageType.Binary, buffer, length, text: null, returnToPool);
        }
    }
}
