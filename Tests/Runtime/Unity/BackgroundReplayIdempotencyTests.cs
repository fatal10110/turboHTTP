using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Mobile;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// What background replay may queue. A request cancelled in flight may already have been applied
    /// by the server, so a non-idempotent method is queued only on a per-request opt-in and every
    /// queued copy reports that the original may have reached the server (RFC 9110 section 9.2.2,
    /// #986). A body that cannot be copied is dropped, never an exception out of the expiry handler,
    /// whatever <see cref="BackgroundNetworkingPolicy.RequireReplayableBodyForQueue"/> says (#987).
    /// </summary>
    [TestFixture]
    public class BackgroundReplayIdempotencyTests
    {
        private const string Target = "https://example.test/purchase";

        [SetUp]
        public void SetUp()
        {
            // The clone-failure test logs on purpose; keep it out of the run log.
            TurboDiagnostics.SetSink(_ => { });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
        }

        [TestCase("POST")]
        [TestCase("PATCH")]
        public void NonIdempotent_CancelledAfterSend_WithoutOptIn_IsNotQueued(string method)
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(requireReplayableBody: true);
                var raised = 0;
                interceptor.RequestQueued += (s, e) => raised++;
                using var request = new UHttpRequest(ParseMethod(method), new Uri(Target))
                    .WithBody(Encoding.UTF8.GetBytes("{\"item\":1}"));

                var sent = new List<UHttpRequest>();
                var failure = await ExpireAfterSendAsync<UHttpException>(interceptor, request, sent);

                Assert.AreEqual(1, sent.Count, "the request was handed to the transport before it expired");
                Assert.AreEqual(UHttpErrorType.Cancelled, failure.HttpError.Type);
                Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.AreEqual(1, interceptor.Dropped);
                Assert.AreEqual(0, raised);
                Assert.IsFalse(interceptor.TryDequeueReplayable(out var none));
                Assert.IsNull(none);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Post_CancelledAfterSend_WithOptIn_IsQueued_AndMayHaveReachedServer()
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(requireReplayableBody: true);
                using var request = new UHttpRequest(HttpMethod.POST, new Uri(Target))
                    .WithBody(Encoding.UTF8.GetBytes("{\"item\":1}"))
                    .WithNonIdempotentBackgroundReplay();

                await ExpireAfterSendAsync<BackgroundRequestQueuedException>(interceptor, request, new List<UHttpRequest>());

                Assert.AreEqual(1, interceptor.Queued);
                Assert.AreEqual(0, interceptor.Dropped);
                Assert.IsFalse(request.BackgroundReplayMayHaveReachedServer(), "the caller's request is not marked");
                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                using (replay)
                {
                    Assert.AreEqual(HttpMethod.POST, replay.Method);
                    Assert.IsTrue(replay.BackgroundReplayMayHaveReachedServer());
                }
            }).GetAwaiter().GetResult();
        }

        [TestCase("GET")]
        [TestCase("PUT")]
        [TestCase("DELETE")]
        public void Idempotent_CancelledAfterSend_IsQueuedWithoutOptIn_AndMayHaveReachedServer(string method)
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(requireReplayableBody: true);
                using var request = new UHttpRequest(ParseMethod(method), new Uri(Target));
                if (method == "PUT")
                    request.WithBody(Encoding.UTF8.GetBytes("state"));

                await ExpireAfterSendAsync<BackgroundRequestQueuedException>(interceptor, request, new List<UHttpRequest>());

                Assert.IsTrue(interceptor.TryDequeueReplayable(out var replay));
                using (replay)
                {
                    Assert.AreEqual(ParseMethod(method), replay.Method);
                    Assert.IsTrue(replay.BackgroundReplayMayHaveReachedServer());
                }
            }).GetAwaiter().GetResult();
        }

        [TestCase("POST")]
        [TestCase("PUT")]
        public void StreamBody_OptionFalse_IsDropped_WithoutEscapingException(string method)
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(requireReplayableBody: false);
                using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("upload"));
                using var request = new UHttpRequest(ParseMethod(method), new Uri(Target))
                    .WithStreamBody(stream, contentLength: 6, leaveOpen: true)
                    .WithNonIdempotentBackgroundReplay();

                var failure = await ExpireAfterSendAsync<UHttpException>(interceptor, request, new List<UHttpRequest>());

                Assert.AreEqual(UHttpErrorType.Cancelled, failure.HttpError.Type);
                Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Expired);
                Assert.AreEqual(1, interceptor.Dropped);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void CloneFailure_IsDropped_WithoutEscapingException()
        {
            Task.Run(async () =>
            {
                using var interceptor = CreateInterceptor(requireReplayableBody: true);
                using var request = UHttpRequest.CreateDerived(
                    HttpMethod.PUT,
                    new Uri(Target),
                    headers: null,
                    new CloneFailingBody(),
                    ownsContent: true,
                    TimeSpan.FromSeconds(30),
                    metadata: null);

                var failure = await ExpireAfterSendAsync<UHttpException>(interceptor, request, new List<UHttpRequest>());

                Assert.AreEqual(UHttpErrorType.Cancelled, failure.HttpError.Type);
                Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
                Assert.AreEqual(0, interceptor.Queued);
                Assert.AreEqual(1, interceptor.Dropped);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void BackgroundReplayExtensions_RejectNull()
        {
            Assert.Throws<ArgumentNullException>(() => BackgroundRequestBuilderExtensions.WithNonIdempotentBackgroundReplay(null));
            Assert.Throws<ArgumentNullException>(() => BackgroundRequestBuilderExtensions.BackgroundReplayMayHaveReachedServer(null));
        }

        private static BackgroundNetworkingInterceptor CreateInterceptor(bool requireReplayableBody)
        {
            return new BackgroundNetworkingInterceptor(
                new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
                    RequireReplayableBodyForQueue = requireReplayableBody
                },
                new BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge());
        }

        // The transport took the request (it may have written every byte), then the expired
        // background scope cancelled it before a response arrived.
        private static Task<T> ExpireAfterSendAsync<T>(
            BackgroundNetworkingInterceptor interceptor,
            UHttpRequest request,
            List<UHttpRequest> sent)
            where T : Exception
        {
            return TestHelpers.AssertThrowsAsync<T>(async () =>
            {
                await TransportDispatchHelper.CollectResponseAsync(
                    interceptor.Wrap((req, handler, ctx, ct) =>
                    {
                        sent.Add(req);
                        throw new OperationCanceledException(ct);
                    }),
                    request,
                    new RequestContext(request),
                    CancellationToken.None);
            });
        }

        private static HttpMethod ParseMethod(string method)
        {
            return (HttpMethod)Enum.Parse(typeof(HttpMethod), method);
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer)
            {
            }

            public override bool CanSeek => false;
        }

        // Claims to be replayable, but its detached copy fails.
        private sealed class CloneFailingBody : UHttpRequestBody
        {
            public override bool IsEmpty => false;

            public override long? Length => 1;

            public override RequestBodyReplayability Replayability => RequestBodyReplayability.Replayable;

            public override bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            internal override ValueTask<RequestBodyReadSession> OpenReadSessionCoreAsync(CancellationToken ct)
            {
                throw new NotSupportedException("The body is never sent.");
            }

            internal override UHttpRequestBody CloneDetachedCore()
            {
                throw new InvalidOperationException("The body cannot be copied.");
            }

            protected override void DisposeCore()
            {
            }
        }
    }
}
