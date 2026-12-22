using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary><see cref="RequestContext.DispatchDerivedAsync"/> and its ownership rules (#76).</summary>
    [TestFixture]
    public class DispatchDerivedTests
    {
        private const int BodyLength = 32;
        private const byte BodyByte = 0x5A;

        public enum DispatchEnd
        {
            Success,
            SynchronousThrow,
            Fault,
            Cancel
        }

        [Test]
        public void ContextShowsTheDerivedRequestOnlyWhileNextRuns([Values] DispatchEnd end)
        {
            AssertAsync.Run(async () =>
            {
                var ownBody = new ProbeMemoryOwner(BodyLength, 0x11);
                using var request = new UHttpRequest(HttpMethod.POST, new Uri(PublicApiClient.Url));
                var derived = request.CreateDerived().WithLeasedBody(ownBody, BodyLength);
                var context = new RequestContext(request);
                var release = Gate.Create();
                var failure = end == DispatchEnd.Cancel
                    ? (Exception)new OperationCanceledException()
                    : new InvalidOperationException("next failed");
                UHttpRequest seen = null;

                async Task EndAsync()
                {
                    await release.Task;
                    if (end != DispatchEnd.Success)
                        throw failure;
                }

                Task Next(UHttpRequest sent, IHttpHandler handler, RequestContext sentContext, CancellationToken ct)
                {
                    Assert.AreSame(derived, sent);
                    seen = sentContext.Request;
                    if (end == DispatchEnd.SynchronousThrow)
                        throw failure;
                    return EndAsync();
                }

                var dispatch = context.DispatchDerivedAsync(
                    Next, request, derived, new NullHandler(), CancellationToken.None);

                Assert.AreSame(derived, seen);
                if (end != DispatchEnd.SynchronousThrow)
                {
                    Assert.AreSame(derived, context.Request);
                    Assert.AreEqual(0, ownBody.DisposeCount);
                }

                release.SetResult(true);
                Exception thrown = null;
                try
                {
                    await dispatch;
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                Assert.AreSame(request, context.Request);
                if (end == DispatchEnd.Success)
                {
                    Assert.IsNull(thrown);
                    Assert.AreEqual(0, ownBody.DisposeCount, "after success the interceptor owns the derived request");
                    derived.Dispose();
                }
                else
                {
                    Assert.AreSame(failure, thrown);
                }

                Assert.AreEqual(1, ownBody.DisposeCount);
            });
        }

        [Test]
        public void SameInstance_IsAPlainCallOfNext()
        {
            var owner = new ProbeMemoryOwner(BodyLength, BodyByte);
            using var request = CreateRequest(owner);
            var context = new RequestContext(request);
            var handler = new NullHandler();
            using var cts = new CancellationTokenSource();
            var expected = Task.FromException(new InvalidOperationException());

            var actual = context.DispatchDerivedAsync(
                (sent, sentHandler, sentContext, ct) =>
                {
                    Assert.AreSame(request, sent);
                    Assert.AreSame(handler, sentHandler);
                    Assert.AreSame(context, sentContext);
                    Assert.AreEqual(cts.Token, ct);
                    return expected;
                },
                request, request, handler, cts.Token);

            Assert.AreSame(expected, actual);
            Assert.IsNotNull(actual.Exception);
            Assert.AreEqual(0, owner.DisposeCount, "the caller's request is not this call's to dispose");
        }

        [Test]
        public void NullArguments_ThrowBeforeAnythingIsSent()
        {
            var ownBody = new ProbeMemoryOwner(BodyLength, BodyByte);
            using var request = new UHttpRequest(HttpMethod.POST, new Uri(PublicApiClient.Url));
            using var derived = request.CreateDerived().WithLeasedBody(ownBody, BodyLength);
            var context = new RequestContext(request);
            var handler = new NullHandler();
            var none = CancellationToken.None;
            DispatchFunc next = (sent, sentHandler, sentContext, ct) =>
            {
                Assert.Fail("next must not run");
                return Task.CompletedTask;
            };

            AssertNull("next", () => context.DispatchDerivedAsync(null, request, derived, handler, none));
            AssertNull("request", () => context.DispatchDerivedAsync(next, null, derived, handler, none));
            AssertNull("derived", () => context.DispatchDerivedAsync(next, request, null, handler, none));
            AssertNull("handler", () => context.DispatchDerivedAsync(next, request, derived, null, none));

            Assert.AreSame(request, context.Request);
            Assert.AreEqual(0, ownBody.DisposeCount, "the caller still owns the derived request");
        }

        /// <summary>
        /// Three attempts, each with a derived request of its own: the same body, its own timeout and header, and
        /// the refused responses discarded. The response refers to the caller's request.
        /// </summary>
        [Test]
        public void RetryInterceptor_SendsTheSameBodyOnEveryAttempt_AndReleasesItOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var watchdog = new CancellationTokenSource(10000);
                var attempts = new List<string>();
                var refused = new List<ProbeResponseBody>();
                using var client = PublicApiClient.Create(
                    async (request, handler, context, ct) =>
                    {
                        Assert.IsTrue(PublicApiClient.HasBody(request, BodyLength, BodyByte));
                        Assert.AreSame(request, context.Request);
                        Assert.AreEqual(TimeSpan.FromSeconds(3), request.Timeout);
                        attempts.Add(request.Headers.Get("X-Attempt"));
                        handler.OnRequestStart(request, context);
                        var last = attempts.Count == 3;
                        var body = new ProbeResponseBody(totalBytes: last ? 0 : 100);
                        if (!last)
                            refused.Add(body);
                        await handler.OnResponseStartAsync(last ? 200 : 503, new HttpHeaders(), body, context);
                    },
                    RetryUnavailableAsync);
                var owner = new ProbeMemoryOwner(BodyLength, BodyByte);
                var request = client.Put(PublicApiClient.Url).WithLeasedBody(owner, BodyLength);

                using (var response = await request.SendBufferedAsync(watchdog.Token))
                {
                    Assert.AreEqual(200, (int)response.StatusCode);
                    Assert.AreSame(request, response.Request);
                    Assert.IsNull(request.Headers.Get("X-Attempt"));
                    Assert.AreEqual(0, owner.DisposeCount, "the response still refers to the caller's request");
                }

                await WaitAsync(owner.ReleasedTask, watchdog.Token);
                Assert.AreEqual(1, owner.DisposeCount);
                CollectionAssert.AreEqual(new[] { "1", "2", "3" }, attempts);
                Assert.AreEqual(2, refused.Count);
                foreach (var body in refused)
                {
                    Assert.AreEqual(100, body.BytesRead);
                    Assert.AreEqual(0, body.AbortCount);
                    Assert.AreEqual(1, body.DisposeCount);
                }
            });
        }

        /// <summary>
        /// Rule 7 of the design against the fix of #1686: the server answers before the upload ends and the caller
        /// disposes everything, yet the dispatch reads the caller's bytes, whichever request the interceptor
        /// reports, for a client-created and for a standalone request.
        /// </summary>
        [Test]
        public void EarlyResponse_BodyStaysReadableUntilTheDerivedDispatchEnds(
            [Values] bool clientCreated,
            [Values] bool reportCallersRequest,
            [Values] bool fail)
        {
            AssertAsync.Run(async () =>
            {
                using var watchdog = new CancellationTokenSource(10000);
                var continueUpload = Gate.Create();
                var uploadRead = Gate.Create();
                var endDispatch = Gate.Create();
                var intact = false;
                InterceptFunc derive = (next, request, handler, context, ct) => context.DispatchDerivedAsync(
                    next,
                    request,
                    request.CreateDerived(TimeSpan.FromSeconds(3)),
                    new ForwardingHandler(handler, reportCallersRequest ? request : null),
                    ct);
                using var client = PublicApiClient.Create(
                    async (request, handler, context, ct) =>
                    {
                        handler.OnRequestStart(request, context);
                        Assert.IsTrue(request.TryGetBufferedContent(out var data));
                        await handler.OnResponseStartAsync(200, new HttpHeaders(), new ProbeResponseBody(), context);

                        await continueUpload.Task;
                        intact = PublicApiClient.IsFilledWith(data.Span, BodyLength, BodyByte);
                        uploadRead.SetResult(true);
                        await endDispatch.Task;
                        if (fail)
                            throw new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "upload failed"));
                    },
                    derive,
                    derive);
                var owner = new ProbeMemoryOwner(BodyLength, BodyByte);

                UHttpStreamingResponse response;
                if (clientCreated)
                {
                    response = await client.Post(PublicApiClient.Url)
                        .WithLeasedBody(owner, BodyLength)
                        .SendStreamingAsync(watchdog.Token);
                }
                else
                {
                    using var request = CreateRequest(owner);
                    response = await client.SendStreamingAsync(request, watchdog.Token);
                }

                response.Dispose();
                Assert.AreEqual(0, owner.DisposeCount, "the dispatch may still read the body");

                continueUpload.SetResult(true);
                await WaitAsync(uploadRead.Task, watchdog.Token);
                Assert.IsTrue(intact, "the bytes the dispatch reads must be the caller's");
                Assert.AreEqual(0, owner.DisposeCount, "the dispatch has not ended");

                endDispatch.SetResult(true);
                await WaitAsync(owner.ReleasedTask, watchdog.Token);
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        /// <summary>The capabilities the XML docs name for a retry in a plugin: all three, and no fewer.</summary>
        [TestCase(PluginCapabilities.None, true)]
        [TestCase(PluginCapabilities.MutateRequests, false)]
        [TestCase(PluginCapabilities.AllowRedispatch, false)]
        [TestCase(PluginCapabilities.MutateResponses, false)]
        public void RetryInAPlugin_NeedsEachDocumentedCapability(PluginCapabilities missing, bool succeeds)
        {
            const PluginCapabilities all = PluginCapabilities.MutateRequests
                | PluginCapabilities.AllowRedispatch
                | PluginCapabilities.MutateResponses;

            AssertAsync.Run(async () =>
            {
                var attempts = 0;
                using var client = PublicApiClient.Create(async (request, handler, context, ct) =>
                {
                    var last = ++attempts == 3;
                    handler.OnRequestStart(request, context);
                    await handler.OnResponseStartAsync(
                        last ? 200 : 503, new HttpHeaders(), new ProbeResponseBody(), context);
                });
                await client.RegisterPluginAsync(new RetryPlugin(all & ~missing));

                PluginException refused = null;
                try
                {
                    using var response = await client.Get(PublicApiClient.Url).SendBufferedAsync();
                    Assert.AreEqual(200, (int)response.StatusCode);
                }
                catch (Exception ex)
                {
                    refused = ex as PluginException ?? ex.InnerException as PluginException;
                    if (refused == null)
                        throw;
                }

                Assert.AreEqual(succeeds, refused == null, refused?.Message);
                if (succeeds)
                    Assert.AreEqual(3, attempts);
            });
        }

        private static async Task RetryUnavailableAsync(
            DispatchFunc next, UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                var attemptHandler = new AttemptHandler(handler, request, attempt == 1, ct);
                var derived = request.CreateDerived(TimeSpan.FromSeconds(3)).WithHeader("X-Attempt", attempt.ToString());
                await context.DispatchDerivedAsync(next, request, derived, attemptHandler, ct).ConfigureAwait(false);
                if (!attemptHandler.RetryRequested)
                    return;
            }
        }

        private static void AssertNull(string parameter, Func<Task> dispatch)
        {
            var error = Assert.Throws<ArgumentNullException>(() => dispatch());
            Assert.AreEqual(parameter, error.ParamName);
        }

        private static async Task WaitAsync(Task task, CancellationToken watchdog)
        {
            var expired = Gate.Create();
            using (watchdog.Register(() => expired.TrySetResult(true)))
            {
                if (await Task.WhenAny(task, expired.Task) != task)
                    Assert.Fail("Test watchdog expired.");
            }

            await task;
        }

        private static UHttpRequest CreateRequest(ProbeMemoryOwner owner) =>
            new UHttpRequest(HttpMethod.POST, new Uri(PublicApiClient.Url)).WithLeasedBody(owner, BodyLength);

        private sealed class AttemptHandler : ForwardingHandler
        {
            private readonly bool _forwardStart;
            private readonly CancellationToken _ct;

            internal AttemptHandler(IHttpHandler inner, UHttpRequest callersRequest, bool forwardStart, CancellationToken ct)
                : base(inner, callersRequest)
            {
                _forwardStart = forwardStart;
                _ct = ct;
            }

            internal bool RetryRequested { get; private set; }

            public override void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                if (_forwardStart)
                    base.OnRequestStart(request, context);
            }

            public override ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                if (statusCode != 503)
                    return base.OnResponseStartAsync(statusCode, headers, body, context);

                RetryRequested = true;
                return context.DiscardResponseBodyAsync(body, TimeSpan.FromSeconds(2), _ct);
            }
        }

        private sealed class RetryPlugin : IHttpPlugin
        {
            internal RetryPlugin(PluginCapabilities capabilities) => Capabilities = capabilities;

            public string Name => "retry";
            public string Version => "1.0";
            public PluginCapabilities Capabilities { get; }

            public ValueTask InitializeAsync(PluginContext context, CancellationToken cancellationToken)
            {
                context.RegisterInterceptor(new LambdaInterceptor(RetryUnavailableAsync));
                return default;
            }

            public ValueTask ShutdownAsync(CancellationToken cancellationToken) => default;
        }
    }
}
