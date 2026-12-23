using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #805: a body-preserving hop sends the body of the received request instead of a copy, every hop that did not
    /// deliver the response is disposed after its dispatch, and each body is released once, by its one owner.
    /// </summary>
    [TestFixture]
    public class RedirectHopOwnershipTests
    {
        private const string Payload = "payload";
        private static readonly Uri Start = new Uri("https://a.test/start");

        public enum BodyKind
        {
            Buffered,
            Leased,
            Factory,
            Stream
        }

        [TestCase(BodyKind.Buffered)]
        [TestCase(BodyKind.Leased)]
        [TestCase(BodyKind.Factory)]
        [TestCase(BodyKind.Stream)]
        public void BodyPreservingChain_SendsTheReceivedBodyOnEveryHop(BodyKind kind)
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner(Payload);
                using var request = CreateRequest(kind, owner);
                var received = request.Content;
                var chain = new Chain(307, 308);
                chain.OnDispatch = async hop =>
                {
                    Assert.AreSame(received, hop.Content);
                    Assert.AreEqual(Payload, await ReadAsync(hop.Content));
                };

                await chain.SendAsync(request);

                Assert.AreEqual(3, chain.Requests.Count);
                Assert.AreEqual(0, owner.DisposeCount, "the received request still owns its body");
                request.Dispose();
                Assert.AreEqual(kind == BodyKind.Leased ? 1 : 0, owner.DisposeCount);
            });
        }

        [Test]
        public void SupersededHops_AreDisposedAfterTheirDispatch_ReceivedAndFinalRequestsAreNot()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, Start);
                var chain = new Chain(302, 307, 301);
                chain.AfterResponse = hop => Assert.IsFalse(IsDisposed(hop), "a hop lives until its dispatch returns");

                await chain.SendAsync(request);

                CollectionAssert.AreEqual(new[] { false, true, true, false }, chain.Requests.ConvertAll(IsDisposed));
            });
        }

        [Test]
        public void FailedHop_IsDisposed_ReceivedRequestIsNot([Values] bool canceled)
        {
            using var request = new UHttpRequest(HttpMethod.GET, Start);
            var chain = new Chain(302);
            chain.OnDispatch = hop => chain.Requests.Count < 2
                ? Task.CompletedTask
                : throw (canceled ? new OperationCanceledException() : (Exception)new IOException("lost"));

            if (canceled)
                AssertAsync.ThrowsAsync<TaskCanceledException>(() => chain.SendAsync(request));
            else
                AssertAsync.ThrowsAsync<IOException>(() => chain.SendAsync(request));

            CollectionAssert.AreEqual(new[] { false, true }, chain.Requests.ConvertAll(IsDisposed));
        }

        // The upload may fail after the response (RFC 9113 Section 8.1): UHttpResponse.Request is still that hop.
        [Test]
        public void HopThatFailsAfterItsResponse_IsNotDisposed()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, Start);
                var chain = new Chain(302);
                chain.AfterResponse = hop =>
                {
                    if (chain.Requests.Count == 2)
                        throw new IOException("upload lost");
                };

                await chain.SendAsync(request);

                CollectionAssert.AreEqual(new[] { false, false }, chain.Requests.ConvertAll(IsDisposed));
            });
        }

        [Test]
        public void HopRefusedBeforeItsDispatch_IsDisposed()
        {
            AssertAsync.Run(async () =>
            {
                using var request = new UHttpRequest(HttpMethod.GET, Start);
                var context = new RequestContext(request);
                var observer = new FailingObserver();
                RedirectHopObservers.Add(context, observer);
                var chain = new Chain(302);

                await chain.SendAsync(request, context);

                Assert.IsNotNull(chain.Inner.Error);
                Assert.AreEqual(1, chain.Requests.Count);
                Assert.IsTrue(IsDisposed(observer.Hop));
            });
        }

        // An interceptor inside the redirect interceptor gave the hop a leased body of its own: the next hop
        // sends that body, so disposing the superseded hop must not release it.
        [Test]
        public void BodyPutOnAHop_StaysReadableOnTheNextHop_AndIsReleasedWithTheChain()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner("changed");
                using var request = new UHttpRequest(HttpMethod.POST, Start, body: Encoding.UTF8.GetBytes(Payload));
                var chain = new Chain(307, 307, 303);
                chain.OnDispatch = async hop =>
                {
                    if (chain.Requests.Count == 2)
                        hop.WithLeasedBody(owner, owner.Memory.Length);
                    if (chain.Requests.Count == 3)
                    {
                        Assert.AreEqual(0, owner.DisposeCount);
                        Assert.AreEqual("changed", await ReadAsync(hop.Content));
                    }

                    if (chain.Requests.Count == 4)
                    {
                        Assert.IsTrue(hop.Content.IsEmpty);
                        Assert.AreEqual(1, owner.DisposeCount, "released with the last hop that sent it");
                    }
                };

                await chain.SendAsync(request);

                Assert.AreEqual(4, chain.Requests.Count);
                Assert.AreEqual(1, owner.DisposeCount);
                Assert.AreEqual(Payload, await ReadAsync(request.Content), "the received body is untouched");
            });
        }

        private static UHttpRequest CreateRequest(BodyKind kind, CountingOwner owner)
        {
            var bytes = Encoding.UTF8.GetBytes(Payload);
            var request = new UHttpRequest(HttpMethod.POST, Start);
            switch (kind)
            {
                case BodyKind.Buffered:
                    return request.WithBody(bytes);
                case BodyKind.Leased:
                    return request.WithLeasedBody(owner, owner.Memory.Length);
                case BodyKind.Factory:
                    return request.WithBodyFactory(_ => new ValueTask<Stream>(new MemoryStream(bytes)), bytes.Length);
                default:
                    return request.WithStreamBody(new MemoryStream(bytes), bytes.Length);
            }
        }

        private static async Task<string> ReadAsync(UHttpRequestBody body)
        {
            using var session = await body.OpenReadSessionAsync(CancellationToken.None);
            var buffer = new byte[64];
            var total = 0;
            int read;
            while ((read = await session.ReadAsync(buffer.AsMemory(total), CancellationToken.None)) > 0)
                total += read;
            return Encoding.UTF8.GetString(buffer, 0, total);
        }

        private static bool IsDisposed(UHttpRequest request)
        {
            try
            {
                _ = request.Content;
                return false;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        /// <summary>Answers the n-th dispatch with the n-th redirect status, then with 200.</summary>
        private sealed class Chain
        {
            private readonly int[] _redirects;
            private readonly DispatchFunc _dispatch;

            public Chain(params int[] redirects)
            {
                _redirects = redirects;
                _dispatch = new RedirectInterceptor().Wrap(DispatchAsync);
            }

            public List<UHttpRequest> Requests { get; } = new List<UHttpRequest>();
            public RecordingHandler Inner { get; } = new RecordingHandler();
            public Func<UHttpRequest, Task> OnDispatch { get; set; }
            public Action<UHttpRequest> AfterResponse { get; set; }

            public Task SendAsync(UHttpRequest request, RequestContext context = null)
            {
                return _dispatch(request, Inner, context ?? new RequestContext(request), CancellationToken.None);
            }

            private async Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                var index = Requests.Count - 1;
                if (OnDispatch != null)
                    await OnDispatch(request);

                var headers = new HttpHeaders();
                var redirects = index < _redirects.Length;
                if (redirects)
                    headers.Set("Location", "/hop" + Requests.Count);
                await handler.OnResponseStartAsync(
                    redirects ? _redirects[index] : (int)HttpStatusCode.OK, headers, null, context);
                AfterResponse?.Invoke(request);
            }
        }

        private sealed class RecordingHandler : IHttpHandler
        {
            public UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                Assert.AreEqual(200, statusCode);
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }

        private sealed class FailingObserver : IRedirectHopRequestObserver
        {
            public UHttpRequest Hop { get; private set; }

            public void OnRedirectRequest(UHttpRequest hopRequest, RequestContext context)
            {
                Hop = hopRequest;
                throw new UHttpException(new UHttpError(UHttpErrorType.InvalidRequest, "refused"));
            }
        }

        private sealed class CountingOwner : IMemoryOwner<byte>
        {
            private readonly byte[] _data;

            public CountingOwner(string text)
            {
                _data = Encoding.UTF8.GetBytes(text);
            }

            public int DisposeCount { get; private set; }

            public Memory<byte> Memory => _data;

            public void Dispose()
            {
                DisposeCount++;
            }
        }
    }
}
