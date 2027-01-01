using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #537: <see cref="BufferedResponseCollectorHandler"/> resolves its response task before it disposes a
    /// staged response, so a staged response whose Dispose throws never leaves SendBufferedAsync pending.
    /// The body is collected (the response is staged), then a late fault arrives; the task completes with
    /// that original fault.
    /// </summary>
    public class BufferedCollectorThrowingDisposeTests
    {
        private const string DisposeFailure = "staged body owner Dispose failed";

        [Test]
        public void OnResponseError_StagedResponseDisposeThrows_TaskFaultsWithOriginalError()
        {
            var owner = new ThrowingOwner();
            var handler = StageResponse(owner, out var context);
            var original = new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "late fault after the body"));

            RunIgnoringDisposeFailure(() => handler.OnResponseError(original, context));

            Assert.AreEqual(1, owner.DisposeCalls, "the staged response is still disposed");
            Assert.IsTrue(handler.ResponseTask.IsFaulted, "the response task must not stay pending");
            Assert.AreSame(original, handler.ResponseTask.Exception.InnerException);
        }

        [Test]
        public void Fail_StagedResponseDisposeThrows_TaskFaultsWithOriginalError()
        {
            var owner = new ThrowingOwner();
            var handler = StageResponse(owner, out _);
            var original = new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "late dispatch fault"));

            RunIgnoringDisposeFailure(() => handler.Fail(original));

            Assert.AreEqual(1, owner.DisposeCalls, "the staged response is still disposed");
            Assert.IsTrue(handler.ResponseTask.IsFaulted, "the response task must not stay pending");
            Assert.AreSame(original, handler.ResponseTask.Exception.InnerException);
        }

        [Test]
        public void Cancel_StagedResponseDisposeThrows_TaskIsCanceled()
        {
            var owner = new ThrowingOwner();
            var handler = StageResponse(owner, out _);

            RunIgnoringDisposeFailure(() => handler.Cancel());

            Assert.AreEqual(1, owner.DisposeCalls, "the staged response is still disposed");
            Assert.IsTrue(handler.ResponseTask.IsCanceled, "the response task must not stay pending");
        }

        [Test]
        public void ResponseDispose_OwnerDisposeThrows_StillReleasesRequestHold()
        {
            var owner = new ThrowingOwner();
            using var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
            var request = client.Get("https://example.test/staged");
            var response = new UHttpResponse(
                System.Net.HttpStatusCode.OK,
                new HttpHeaders(),
                new System.Buffers.ReadOnlySequence<byte>(new byte[] { 1, 2, 3 }),
                owner,
                TimeSpan.Zero,
                request);
            response.HoldRequest();
            request.Dispose();
            Assert.IsTrue(request.IsLeaseActive, "the response holds the request");

            RunIgnoringDisposeFailure(response.Dispose);

            Assert.AreEqual(1, owner.DisposeCalls);
            Assert.IsFalse(request.IsLeaseActive, "the request hold is released even though the body owner threw");
        }

        private static BufferedResponseCollectorHandler StageResponse(ThrowingOwner owner, out RequestContext context)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/staged"));
            context = new RequestContext(request);
            var handler = new BufferedResponseCollectorHandler(request, context, CancellationToken.None);
            var source = new DetachedBodySource(new DetachedBufferedBody(new byte[] { 1, 2, 3 }, owner));

            var start = handler.OnResponseStartAsync(200, new HttpHeaders(), source, context);
            Assert.IsTrue(start.IsCompletedSuccessfully, "a detached body is collected synchronously");
            Assert.IsFalse(handler.ResponseTask.IsCompleted, "the response is staged until the dispatch completes");
            return handler;
        }

        private static void RunIgnoringDisposeFailure(Action action)
        {
            // Whether the Dispose failure also surfaces to the caller is not what this test pins.
            try
            {
                action();
            }
            catch (InvalidOperationException ex) when (ex.Message == DisposeFailure)
            {
            }
        }

        private sealed class ThrowingOwner : IDisposable
        {
            public int DisposeCalls;

            public void Dispose()
            {
                Interlocked.Increment(ref DisposeCalls);
                throw new InvalidOperationException(DisposeFailure);
            }
        }

        /// <summary>A body source that hands its buffered body over through TryDetachBufferedBody.</summary>
        private sealed class DetachedBodySource : IResponseBodySource
        {
            private readonly DetachedBufferedBody _body;

            public DetachedBodySource(DetachedBufferedBody body)
            {
                _body = body;
            }

            public long? Length => 3;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = _body;
                return true;
            }

            public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct) => new ValueTask<int>(0);

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync() => default;
        }
    }
}
