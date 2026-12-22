using System;
using System.Buffers;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #577: the public <see cref="UHttpResponse"/> constructor never takes ownership of the caller's body
    /// array, whatever <c>bodyFromPool</c> says, so disposing the response returns nothing to a pool.
    /// </summary>
    [TestFixture]
    public class UHttpResponseCallerArrayTests
    {
        [SetUp]
        public void DrainFinalizers()
        {
            // Responses that earlier tests dropped count their buffers when finalized.
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // 1000 is no ArrayPool bucket size (the shared pool rejects such an array); 1024 is one.
        [TestCase(1000, true)]
        [TestCase(1024, true)]
        [TestCase(1000, false)]
        public void Dispose_NeverReturnsCallerArrayToPool(int length, bool bodyFromPool)
        {
            var array = new byte[length];
            array.AsSpan().Fill(0x5A);
            var before = ByteArrayPool.GetDiagnostics();

            var response = NewResponse(array, bodyFromPool);
            Assert.That(response.Body.ToArray(), Is.EqualTo(array));
            Assert.DoesNotThrow(() => response.Dispose());

            var after = ByteArrayPool.GetDiagnostics();
            Assert.That(after.ReturnCount, Is.EqualTo(before.ReturnCount), "the caller's array went to the pool");
            Assert.That(after.ActiveCount, Is.EqualTo(before.ActiveCount));
        }

        [Test]
        public void BodyFromPool_WithMemoryThatIsNotArrayBacked_IsIgnored()
        {
            using var native = new NonArrayMemory(new byte[] { 1, 2, 3 });

            using var response = NewResponse(native.Memory, bodyFromPool: true);

            Assert.That(response.Body.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
        }

        private static UHttpResponse NewResponse(ReadOnlyMemory<byte> body, bool bodyFromPool) =>
            new UHttpResponse(
                HttpStatusCode.OK,
                new HttpHeaders(),
                body,
                TimeSpan.Zero,
                new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/")),
                bodyFromPool: bodyFromPool);

        /// <summary>Memory for which <c>MemoryMarshal.TryGetArray</c> fails, as for native memory.</summary>
        private sealed class NonArrayMemory : MemoryManager<byte>
        {
            private readonly byte[] _bytes;

            public NonArrayMemory(byte[] bytes) => _bytes = bytes;

            public override Span<byte> GetSpan() => _bytes;

            public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

            public override void Unpin() { }

            protected override void Dispose(bool disposing) { }
        }
    }
}
