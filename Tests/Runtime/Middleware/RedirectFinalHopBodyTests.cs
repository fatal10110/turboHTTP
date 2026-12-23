using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #1763: the hop whose response was delivered stays usable as <see cref="UHttpResponse.Request"/>, but a body
    /// it owns is released once, after its dispatch has returned. A body it shares is not its to release.
    /// </summary>
    [TestFixture]
    public class RedirectFinalHopBodyTests
    {
        private const string Payload = "payload";
        private static readonly Uri Start = new Uri("https://a.test/start");

        // The dispatch returns some time after the response: an upload may outlive it (RFC 9113 Section 8.1).
        [Test]
        public void LeasedBodyPutOnTheFinalHop_IsReleasedOnceItsDispatchHasReturned()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner(Payload);
                using var request = CreateRequest();
                var responded = NewSignal();
                var uploadEnded = NewSignal();
                var chain = new Chain(307);
                chain.OnDispatch = hop => PutBodyOnHop(chain, 2, hop, owner);
                chain.AfterResponse = async hop =>
                {
                    responded.SetResult(true);
                    await uploadEnded.Task;
                };

                var send = chain.SendAsync(request);
                await responded.Task;
                Assert.AreEqual(0, owner.DisposeCount, "the upload of the hop may still read the body");
                uploadEnded.SetResult(true);
                await send;

                Assert.AreEqual(2, chain.Requests.Count);
                Assert.AreEqual(1, owner.DisposeCount);
                chain.Requests[1].Dispose();
                Assert.AreEqual(1, owner.DisposeCount, "disposing the hop does not release the body again");
            });
        }

        [Test]
        public void BodyTakenOverByTheFinalHop_IsReleasedOnceItsDispatchHasReturned()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner(Payload);
                using var request = CreateRequest();
                var chain = new Chain(307, 308);
                chain.OnDispatch = hop => PutBodyOnHop(chain, 2, hop, owner);
                chain.AfterResponse = hop =>
                {
                    Assert.AreSame(chain.Requests[1].Content, hop.Content);
                    Assert.AreEqual(0, owner.DisposeCount);
                    return Task.CompletedTask;
                };

                await chain.SendAsync(request);

                Assert.AreEqual(3, chain.Requests.Count);
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        [Test]
        public void FinalHopThatFailsAfterItsResponse_ReleasesItsBodyOnce([Values] bool canceled)
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner(Payload);
                using var request = CreateRequest();
                var chain = new Chain(307);
                chain.OnDispatch = hop => PutBodyOnHop(chain, 2, hop, owner);
                chain.AfterResponse = hop =>
                    throw (canceled ? new OperationCanceledException() : (Exception)new IOException("upload lost"));

                await chain.SendAsync(request);

                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        [Test]
        public void StreamBodyPutOnTheFinalHop_IsClosedUnlessLeftOpen([Values] bool leaveOpen)
        {
            AssertAsync.Run(async () =>
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Payload));
                using var request = CreateRequest();
                var chain = new Chain(307);
                chain.OnDispatch = hop =>
                {
                    if (chain.Requests.Count == 2)
                        hop.WithStreamBody(stream, stream.Length, leaveOpen);
                };
                chain.AfterResponse = hop =>
                {
                    Assert.IsTrue(stream.CanRead);
                    return Task.CompletedTask;
                };

                await chain.SendAsync(request);

                Assert.AreEqual(leaveOpen, stream.CanRead);
            });
        }

        [Test]
        public void ReceivedBody_IsNotReleasedByTheFinalHop([Values] bool receivedIsDerived)
        {
            AssertAsync.Run(async () =>
            {
                var owner = new CountingOwner(Payload);
                using var source = new UHttpRequest(HttpMethod.POST, Start).WithLeasedBody(owner, Payload.Length);
                var received = receivedIsDerived ? source.CreateDerived() : source;
                var chain = new Chain(307);

                await chain.SendAsync(received);

                Assert.AreEqual(2, chain.Requests.Count);
                Assert.AreSame(source.Content, chain.Requests[1].Content);
                Assert.AreEqual(0, owner.DisposeCount);
                Assert.AreEqual(Payload, ReadBuffered(source));
                source.Dispose();
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        // What the XML docs of UHttpResponse.Request promise.
        [Test]
        public void ReleasedBody_StaysOnTheHopWithItsLength_ButHasNoData()
        {
            AssertAsync.Run(async () =>
            {
                using var request = CreateRequest();
                var chain = new Chain(307);
                UHttpRequestBody sent = null;
                chain.OnDispatch = hop =>
                {
                    PutBodyOnHop(chain, 2, hop, new CountingOwner(Payload));
                    sent = hop.Content;
                };

                await chain.SendAsync(request);

                var final = chain.Requests[1];
                Assert.AreSame(sent, final.Content);
                Assert.IsFalse(final.Content.IsEmpty);
                Assert.AreEqual(Payload.Length, final.Content.Length);
                Assert.Throws<ObjectDisposedException>(() => final.TryGetBufferedContent(out _));
            });
        }

        [TestCase(302, "")]
        [TestCase(307, "changed")]
        public void OwnedBodyWithoutResources_StaysReadableOnTheFinalHop(int status, string expected)
        {
            AssertAsync.Run(async () =>
            {
                using var request = CreateRequest();
                var chain = new Chain(status);
                chain.OnDispatch = hop =>
                {
                    if (chain.Requests.Count == 2 && expected.Length > 0)
                        hop.WithBody(expected);
                };

                await chain.SendAsync(request);

                Assert.AreEqual(expected, ReadBuffered(chain.Requests[1]));
            });
        }

        [Test]
        public void BodyThatFailsToRelease_DoesNotFailTheDeliveredResponse()
        {
            var messages = new List<string>();
            // The sink is process-wide: body finalizers of earlier tests may write to it from their own thread.
            TurboDiagnostics.SetSink(message =>
            {
                if (!message.Contains("[Redirect]"))
                    return;

                lock (messages)
                    messages.Add(message);
            });
            try
            {
                AssertAsync.Run(async () =>
                {
                    var owner = new CountingOwner(Payload) { DisposeFailure = new InvalidOperationException("secret") };
                    using var request = CreateRequest();
                    var chain = new Chain(307);
                    chain.OnDispatch = hop => PutBodyOnHop(chain, 2, hop, owner);

                    await chain.SendAsync(request);

                    Assert.AreEqual(1, owner.DisposeCount);
                });
            }
            finally
            {
                TurboDiagnostics.ResetSink();
            }

            lock (messages)
            {
                Assert.AreEqual(1, messages.Count);
                StringAssert.Contains(nameof(InvalidOperationException), messages[0]);
                StringAssert.DoesNotContain("secret", messages[0]);
            }
        }

        private static UHttpRequest CreateRequest()
        {
            return new UHttpRequest(HttpMethod.POST, Start, body: Encoding.UTF8.GetBytes("received"));
        }

        private static void PutBodyOnHop(Chain chain, int dispatch, UHttpRequest hop, CountingOwner owner)
        {
            if (chain.Requests.Count == dispatch)
                hop.WithLeasedBody(owner, Payload.Length);
        }

        private static string ReadBuffered(UHttpRequest request)
        {
            Assert.IsTrue(request.TryGetBufferedContent(out var data));
            return Encoding.UTF8.GetString(data.Span);
        }

        private static TaskCompletionSource<bool> NewSignal()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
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
            public Action<UHttpRequest> OnDispatch { get; set; }

            /// <summary>Runs after the final response, before its dispatch returns.</summary>
            public Func<UHttpRequest, Task> AfterResponse { get; set; }

            public Task SendAsync(UHttpRequest request)
            {
                return _dispatch(request, new FinalResponseHandler(), new RequestContext(request), CancellationToken.None);
            }

            private async Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                var index = Requests.Count - 1;
                OnDispatch?.Invoke(request);

                var headers = new HttpHeaders();
                var redirects = index < _redirects.Length;
                if (redirects)
                    headers.Set("Location", "/hop" + Requests.Count);
                await handler.OnResponseStartAsync(redirects ? _redirects[index] : 200, headers, null, context);
                if (!redirects && AfterResponse != null)
                    await AfterResponse(request);
            }
        }

        private sealed class FinalResponseHandler : IHttpHandler
        {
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
                Assert.Fail("unexpected error: " + error);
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

            public Exception DisposeFailure { get; set; }

            public Memory<byte> Memory => _data;

            public void Dispose()
            {
                DisposeCount++;
                if (DisposeFailure != null)
                    throw DisposeFailure;
            }
        }
    }
}
