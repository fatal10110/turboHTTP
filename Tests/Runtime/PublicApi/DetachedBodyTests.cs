using System;
using System.Buffers;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary>
    /// A handler outside the friend list can take a buffered body, read it, and release its pooled memory
    /// exactly once (#518).
    /// </summary>
    [TestFixture]
    public class DetachedBodyTests
    {
        private const int BodyLength = 48;
        private const byte BodyByte = 0x33;

        [Test]
        public void ThirdPartyHandler_ReadsTheDetachedBody_AndReleasesItOnce()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new ProbeMemoryOwner(BodyLength, BodyByte);
                var handler = new DetachingHandler();
                using var request = new UHttpRequest(HttpMethod.GET, new Uri(PublicApiClient.Url));

                await handler.OnResponseStartAsync(
                    200, new HttpHeaders(), new DetachableBody(owner), new RequestContext(request));

                Assert.IsTrue(PublicApiClient.IsFilledWith(handler.Received, BodyLength, BodyByte));
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        /// <summary>A wrapper hands the body on; the response that adopts it releases the memory, once.</summary>
        [Test]
        public void RewrappedBody_IsReleasedWithTheResponse_Once()
        {
            AssertAsync.Run(async () =>
            {
                var owner = new ProbeMemoryOwner(BodyLength, BodyByte);
                using var client = PublicApiClient.Create(
                    async (request, handler, context, ct) =>
                    {
                        handler.OnRequestStart(request, context);
                        await handler.OnResponseStartAsync(
                            200, new HttpHeaders(), new DetachableBody(owner), context);
                    },
                    (next, request, handler, context, ct) => next(request, new SkippingHandler(handler), context, ct));

                using (var response = await client.Get(PublicApiClient.Url).SendBufferedAsync())
                {
                    Assert.IsTrue(PublicApiClient.IsFilledWith(response.Body.ToArray(), BodyLength - 8, BodyByte));
                    Assert.AreEqual(0, owner.DisposeCount);
                }

                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        [Test]
        public void DisposeRacingOnCopies_ReleasesTheMemoryOnce()
        {
            AssertAsync.Run(async () =>
            {
                for (var round = 0; round < 50; round++)
                {
                    var owner = new ProbeMemoryOwner(BodyLength, BodyByte);
                    var body = new DetachedBufferedBody(owner.Memory, owner);
                    var start = Gate.Create();
                    var racers = new Task[4];
                    for (var i = 0; i < racers.Length; i++)
                    {
                        var copy = body;
                        racers[i] = Task.Run(async () =>
                        {
                            await start.Task;
                            copy.Dispose();
                        });
                    }

                    start.SetResult(true);
                    await Task.WhenAll(racers);
                    Assert.AreEqual(1, owner.DisposeCount);
                }
            });
        }

        [Test]
        public void DefaultValueAndBodyWithoutOwner_CanBeReadAndDisposed()
        {
            var empty = default(DetachedBufferedBody);
            var unowned = new DetachedBufferedBody(new byte[] { 1, 2, 3 });

            Assert.IsTrue(empty.Sequence.IsEmpty);
            empty.Dispose();
            unowned.Dispose();
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, unowned.Sequence.ToArray());
        }

        private sealed class DetachableBody : ProbeResponseBody
        {
            private readonly ProbeMemoryOwner _owner;

            internal DetachableBody(ProbeMemoryOwner owner)
                : base(owner.Memory.Length, owner.Memory.Length) => _owner = owner;

            public override bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = new DetachedBufferedBody(_owner.Memory, _owner);
                return true;
            }
        }

        private sealed class DetachingHandler : IHttpHandler
        {
            internal byte[] Received { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                Assert.IsTrue(body.TryDetachBufferedBody(out var detached));
                using (detached)
                {
                    Received = detached.Sequence.ToArray();
                }

                detached.Dispose();
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }

        /// <summary>Drops the first eight bytes, with the detached body as owner of the shorter one.</summary>
        private sealed class SkippingHandler : ForwardingHandler
        {
            internal SkippingHandler(IHttpHandler inner)
                : base(inner)
            {
            }

            public override ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context) =>
                base.OnResponseStartAsync(statusCode, headers, new SkippingBody(body), context);
        }

        private sealed class SkippingBody : ProbeResponseBody
        {
            private readonly IResponseBodySource _inner;

            internal SkippingBody(IResponseBodySource inner) => _inner = inner;

            public override bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                if (!_inner.TryDetachBufferedBody(out var detached))
                    return false;

                body = new DetachedBufferedBody(detached.Sequence.Slice(8), detached);
                return true;
            }
        }
    }
}
