using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1686: a dispatch may still read the request body after its response was delivered (an HTTP/2 upload that
    /// outlives an early response). The body's pooled memory stays out of the pool until that dispatch ends,
    /// whoever created the request and whether or not an interceptor dispatches a copy of it, and is then
    /// released exactly once.
    /// </summary>
    [TestFixture]
    public class RequestBodyDispatchHoldTests
    {
        private const int BodyLength = 64;
        private const byte BodyByte = 0x5A;

        public enum DispatchEnd
        {
            Success,
            Fault,
            Cancel
        }

        [Test]
        public void DisposedRequestAndResponse_BodyStaysReadableUntilDispatchEnds_ThenReleasedOnce(
            [Values] bool clientCreated,
            [Values] bool rewritingInterceptor,
            [Values] DispatchEnd end)
        {
            AssertAsync.Run(async () =>
            {
                using var watchdog = new CancellationTokenSource(10000);
                var transport = new EarlyResponseTransport(end);
                using var client = CreateClient(transport, rewritingInterceptor);
                var owner = new OverwritingMemoryOwner(BodyLength, BodyByte);

                var response = await SendAndDisposeRequestAsync(client, owner, clientCreated, watchdog.Token);
                response.Dispose();

                Assert.AreEqual(0, owner.DisposeCount, "the dispatch may still read the body");
                transport.ContinueUpload();
                await transport.UploadRead.WaitWithWatchdog(watchdog.Token);
                Assert.IsTrue(transport.BodyWasIntact, "the bytes the dispatch reads must be the caller's");
                Assert.AreEqual(0, owner.DisposeCount, "the dispatch has not ended");

                transport.EndDispatch();
                await owner.Released.WaitWithWatchdog(watchdog.Token);
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        [Test]
        public void DispatchEndsFirst_BodyReleasedOnceWithTheRequest([Values] bool clientCreated)
        {
            AssertAsync.Run(async () =>
            {
                using var watchdog = new CancellationTokenSource(10000);
                var transport = new EarlyResponseTransport(DispatchEnd.Success);
                transport.ContinueUpload();
                transport.EndDispatch();
                using var client = CreateClient(transport, rewritingInterceptor: true);
                var owner = new OverwritingMemoryOwner(BodyLength, BodyByte);

                var response = await SendAndDisposeRequestAsync(client, owner, clientCreated, watchdog.Token);
                response.Dispose();

                await owner.Released.WaitWithWatchdog(watchdog.Token);
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        /// <summary>No response is delivered: the send fails or is cancelled, streaming or buffered.</summary>
        [Test]
        public void SendFailsWithoutResponse_BodyReleasedOnceAfterRequestDispose(
            [Values] bool clientCreated,
            [Values] bool streaming,
            [Values(DispatchEnd.Fault, DispatchEnd.Cancel)] DispatchEnd end,
            [Values] bool synchronously)
        {
            AssertAsync.Run(async () =>
            {
                var transport = new DelegateTransport((request, handler, context, ct) =>
                {
                    var failure = CreateFailure(end);
                    if (synchronously)
                        throw failure;
                    return Task.FromException(failure);
                });
                using var client = CreateClient(transport, rewritingInterceptor: false);
                var owner = new OverwritingMemoryOwner(BodyLength, BodyByte);
                using var request = CreateRequest(client, owner, clientCreated);

                Exception thrown = null;
                try
                {
                    if (streaming)
                        (await client.SendStreamingAsync(request)).Dispose();
                    else
                        (await client.SendBufferedAsync(request)).Dispose();
                }
                catch (Exception ex) when (ex is UHttpException || ex is OperationCanceledException)
                {
                    thrown = ex;
                }

                Assert.IsNotNull(thrown);
                Assert.AreEqual(0, owner.DisposeCount, "the caller still owns the request");

                // The hold ends before the caller sees the outcome, so the release needs no waiting here.
                request.Dispose();
                request.Dispose();
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        /// <summary>
        /// A send that reports its error while the dispatch still runs: the caller disposes the request at once.
        /// </summary>
        [Test]
        public void ErrorReportedBeforeDispatchEnds_BodyHeldUntilDispatchEnds([Values] bool streaming)
        {
            AssertAsync.Run(async () =>
            {
                using var watchdog = new CancellationTokenSource(10000);
                var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var transport = new DelegateTransport((request, handler, context, ct) =>
                {
                    handler.OnResponseError(
                        new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "reported early")), context);
                    return end.Task;
                });
                using var client = CreateClient(transport, rewritingInterceptor: false);
                var owner = new OverwritingMemoryOwner(BodyLength, BodyByte);
                var request = CreateRequest(client, owner, clientCreated: true);

                await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    if (streaming)
                        (await request.SendStreamingAsync()).Dispose();
                    else
                        (await request.SendBufferedAsync()).Dispose();
                });

                Assert.AreEqual(0, owner.DisposeCount, "the dispatch still runs");
                end.SetResult(true);
                await owner.Released.WaitWithWatchdog(watchdog.Token);
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        [Test]
        public void DispatchReturnsNullTask_DoesNotKeepTheBody()
        {
            var transport = new DelegateTransport((request, handler, context, ct) => null);
            using var client = CreateClient(transport, rewritingInterceptor: false);
            var owner = new OverwritingMemoryOwner(BodyLength, BodyByte);
            var request = CreateRequest(client, owner, clientCreated: true);

            AssertAsync.ThrowsAsync<UHttpException, UHttpStreamingResponse>(() => request.SendStreamingAsync());

            Assert.AreEqual(1, owner.DisposeCount);
        }

        private static async Task<UHttpStreamingResponse> SendAndDisposeRequestAsync(
            UHttpClient client, OverwritingMemoryOwner owner, bool clientCreated, CancellationToken ct)
        {
            var request = CreateRequest(client, owner, clientCreated);
            if (clientCreated)
                return await request.SendStreamingAsync(ct);

            using (request)
                return await client.SendStreamingAsync(request, ct);
        }

        private static UHttpRequest CreateRequest(UHttpClient client, IMemoryOwner<byte> owner, bool clientCreated)
        {
            const string url = "https://example.test/upload";
            var request = clientCreated
                ? client.Post(url)
                : new UHttpRequest(HttpMethod.POST, new Uri(url));
            return request.WithLeasedBody(owner);
        }

        private static UHttpClient CreateClient(IHttpTransport transport, bool rewritingInterceptor)
        {
            var options = new UHttpClientOptions { Transport = transport, DisposeTransport = true };
            if (rewritingInterceptor)
            {
                var defaults = new HttpHeaders();
                defaults.Set("X-Rewritten", "1");
                options.Interceptors.Add(new DefaultHeadersInterceptor(defaults));
            }

            return new UHttpClient(options);
        }

        private static Exception CreateFailure(DispatchEnd end)
        {
            return end == DispatchEnd.Cancel
                ? (Exception)new OperationCanceledException()
                : new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "dispatch failed"));
        }

        /// <summary>
        /// Takes the body memory as the HTTP/2 upload does, delivers a complete response, and reads the memory
        /// only when the test says so; then ends the way it was told to.
        /// </summary>
        private sealed class EarlyResponseTransport : IHttpTransport
        {
            private readonly DispatchEnd _end;
            private readonly TaskCompletionSource<bool> _continueUpload = CreateGate();
            private readonly TaskCompletionSource<bool> _uploadRead = CreateGate();
            private readonly TaskCompletionSource<bool> _endDispatch = CreateGate();

            public EarlyResponseTransport(DispatchEnd end) => _end = end;

            public bool BodyWasIntact { get; private set; }
            public Task UploadRead => _uploadRead.Task;

            public void ContinueUpload() => _continueUpload.TrySetResult(true);
            public void EndDispatch() => _endDispatch.TrySetResult(true);

            public async Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
            {
                handler.OnRequestStart(request, context);
                Assert.IsTrue(request.Content.TryGetBufferedData(out var data));
                await handler.OnResponseStartAsync(
                    200, new HttpHeaders(), new BufferedResponseBodySource(ReadOnlyMemory<byte>.Empty), context);

                await _continueUpload.Task;
                BodyWasIntact = data.Length == BodyLength && IsFilledWith(data.Span, BodyByte);
                _uploadRead.TrySetResult(true);

                await _endDispatch.Task;
                if (_end != DispatchEnd.Success)
                    throw CreateFailure(_end);
            }

            public void Dispose()
            {
            }

            private static bool IsFilledWith(ReadOnlySpan<byte> span, byte value)
            {
                for (int i = 0; i < span.Length; i++)
                {
                    if (span[i] != value)
                        return false;
                }

                return true;
            }

            private static TaskCompletionSource<bool> CreateGate() =>
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class DelegateTransport : IHttpTransport
        {
            private readonly DispatchFunc _dispatch;

            public DelegateTransport(DispatchFunc dispatch) => _dispatch = dispatch;

            public Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
                => _dispatch(request, handler, context, cancellationToken);

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// A pooled buffer whose next renter writes at once: disposing it overwrites the memory, so a read after
    /// the release is visible in the bytes.
    /// </summary>
    internal sealed class OverwritingMemoryOwner : IMemoryOwner<byte>
    {
        private readonly byte[] _buffer;
        private readonly TaskCompletionSource<bool> _released =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;

        public OverwritingMemoryOwner(int length, byte fill)
        {
            _buffer = new byte[length];
            _buffer.AsSpan().Fill(fill);
        }

        public Memory<byte> Memory => _buffer;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public Task Released => _released.Task;

        public void Dispose()
        {
            _buffer.AsSpan().Fill(0xEE);
            Interlocked.Increment(ref _disposeCount);
            _released.TrySetResult(true);
        }
    }

    internal static class WatchdogTaskExtensions
    {
        /// <summary>Waits for <paramref name="task"/>; fails the test when the watchdog fires first.</summary>
        public static async Task WaitWithWatchdog(this Task task, CancellationToken watchdog)
        {
            var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (watchdog.Register(() => expired.TrySetResult(true)))
            {
                if (await Task.WhenAny(task, expired.Task) != task)
                    Assert.Fail("Test watchdog expired.");
            }

            await task;
        }
    }
}
