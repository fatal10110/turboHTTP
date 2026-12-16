using System;
using System.Buffers;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #572: a Dispose that lands inside BeginSend, after its disposed check and before it claims the
    /// send, must not let the send start on the lease that Dispose just completed. The interleaving is
    /// forced through <see cref="UHttpRequest.BeforeSendClaimForTesting"/>, without threads or timing.
    /// </summary>
    [TestFixture]
    public class UHttpRequestSendDisposeRaceTests
    {
        [Test]
        public void BeginSend_DisposeAfterDisposedCheck_ThrowsAndLeaseStaysCompleted()
        {
            using var client = CreateClient(out _);
            var owner = new CountingMemoryOwner(4);
            var request = client.Post("https://example.test/race").WithLeasedBody(owner, 4);
            request.BeforeSendClaimForTesting = request.Dispose;

            Assert.Throws<ObjectDisposedException>(() => request.BeginSend());

            Assert.IsFalse(request.IsLeaseActive);
            Assert.AreEqual(1, owner.DisposeCount, "The body is released exactly once, by the completed lease.");

            // A second Dispose is a no-op and the stale request stays unusable.
            request.Dispose();
            Assert.AreEqual(1, owner.DisposeCount);
            Assert.Throws<ObjectDisposedException>(() => request.BeginSend());
        }

        [Test]
        public void SendBufferedAsync_DisposeAfterDisposedCheck_NeverReachesTransport()
        {
            using var client = CreateClient(out var transport);
            var owner = new CountingMemoryOwner(4);
            var request = client.Post("https://example.test/race").WithLeasedBody(owner, 4);
            request.BeforeSendClaimForTesting = request.Dispose;

            AssertAsync.ThrowsAsync<ObjectDisposedException, UHttpResponse>(() => client.SendBufferedAsync(request));

            Assert.AreEqual(0, transport.RequestCount, "No send may start on a completed lease.");
            Assert.IsFalse(request.IsLeaseActive);
            Assert.AreEqual(1, owner.DisposeCount);
        }

        [Test]
        public void SendStreamingAsync_DisposeAfterDisposedCheck_NeverReachesTransport()
        {
            using var client = CreateClient(out var transport);
            var owner = new CountingMemoryOwner(4);
            var request = client.Post("https://example.test/race").WithLeasedBody(owner, 4);
            request.BeforeSendClaimForTesting = request.Dispose;

            AssertAsync.ThrowsAsync<ObjectDisposedException, UHttpStreamingResponse>(
                () => client.SendStreamingAsync(request));

            Assert.AreEqual(0, transport.RequestCount, "No send may start on a completed lease.");
            Assert.IsFalse(request.IsLeaseActive);
            Assert.AreEqual(1, owner.DisposeCount);
        }

        [Test]
        public void BeginSend_WithoutConcurrentDispose_StillClaimsTheSend()
        {
            using var client = CreateClient(out _);
            var owner = new CountingMemoryOwner(4);
            var request = client.Post("https://example.test/race").WithLeasedBody(owner, 4);

            request.BeginSend();
            Assert.Throws<InvalidOperationException>(() => request.BeginSend());

            // Dispose during the send defers the release to EndSend.
            request.Dispose();
            Assert.AreEqual(0, owner.DisposeCount);
            request.EndSend();
            Assert.IsFalse(request.IsLeaseActive);
            Assert.AreEqual(1, owner.DisposeCount);
        }

        private static UHttpClient CreateClient(out MockTransport transport)
        {
            transport = new MockTransport();
            return new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            });
        }

        private sealed class CountingMemoryOwner : IMemoryOwner<byte>
        {
            private int _disposeCount;

            public CountingMemoryOwner(int length)
            {
                Memory = new byte[length];
            }

            public Memory<byte> Memory { get; }

            public int DisposeCount => Volatile.Read(ref _disposeCount);

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
            }
        }
    }
}
