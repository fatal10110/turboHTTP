using System;
using System.Buffers;
using NUnit.Framework;
using TurboHTTP.Observability;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1064: <see cref="PooledBuffer{T}"/> throws <see cref="ObjectDisposedException"/> (never a
    /// NullReferenceException) on use after dispose in every configuration, and the allocation
    /// stack trace and double-dispose throw come only from <c>TURBOHTTP_POOL_DIAGNOSTICS</c>,
    /// not from <c>DEBUG</c>.
    /// </summary>
    [TestFixture]
    public class PooledBufferDisposeTests
    {
        private sealed class CountingOwner : IMemoryOwner<byte>
        {
            private readonly byte[] _array = new byte[16];
            public int DisposeCount;
            public Memory<byte> Memory => _array;
            public void Dispose() => DisposeCount++;
        }

        [Test]
        public void Memory_BeforeDispose_IsSlicedToLength()
        {
            var buffer = new PooledBuffer<byte>(new CountingOwner(), 5);

            Assert.AreEqual(5, buffer.Memory.Length);
        }

        [Test]
        public void Memory_AfterDispose_ThrowsObjectDisposedException()
        {
            var owner = new CountingOwner();
            var buffer = new PooledBuffer<byte>(owner, 8);
            buffer.Dispose();

            var ex = Assert.Throws<ObjectDisposedException>(() => _ = buffer.Memory);
            Assert.AreEqual(1, owner.DisposeCount);
#if !TURBOHTTP_POOL_DIAGNOSTICS
            StringAssert.DoesNotContain("Allocation site", ex.Message,
                "DEBUG alone must not capture an allocation stack trace");
#else
            StringAssert.Contains("Allocation site", ex.Message);
#endif
        }

        [Test]
        public void Dispose_Twice_ReturnsInnerOwnerOnce()
        {
            var owner = new CountingOwner();
            var buffer = new PooledBuffer<byte>(owner, 8);
            buffer.Dispose();

#if !TURBOHTTP_POOL_DIAGNOSTICS
            Assert.DoesNotThrow(buffer.Dispose, "a second Dispose is a no-op without TURBOHTTP_POOL_DIAGNOSTICS");
#else
            Assert.Throws<InvalidOperationException>(buffer.Dispose);
#endif
            Assert.AreEqual(1, owner.DisposeCount);
        }
    }
}
