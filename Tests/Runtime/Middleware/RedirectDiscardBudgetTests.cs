using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// The body of a followed redirect is discarded within a byte budget, or handed to the
    /// transport's bounded self-drain (#1494).
    /// </summary>
    public class RedirectDiscardBudgetTests
    {
        private const long Budget = ResponseBodyDiscardHelper.IntermediateBodyDiscardBudgetBytes;

        [Test]
        public void LargeRedirectBodyOfUnknownLength_ReadsAtMostTheBudget_ThenAborts()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(
                    IntermediateBodyCountingSource.LargeBodyBytes, declaredLength: null);

                await FollowRedirectAsync(body, selfDrainingTransport: false);

                Assert.That(body.BytesRead, Is.LessThanOrEqualTo(Budget + 1));
                Assert.That(body.BytesRead, Is.GreaterThan(0));
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void RedirectBodyDeclaringLengthAboveBudget_IsAbortedWithoutReading()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(
                    IntermediateBodyCountingSource.LargeBodyBytes,
                    declaredLength: IntermediateBodyCountingSource.LargeBodyBytes);

                await FollowRedirectAsync(body, selfDrainingTransport: false);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void RedirectBodyEndingExactlyAtBudget_IsReadToItsEnd_AndNotAborted()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(Budget, declaredLength: null);

                await FollowRedirectAsync(body, selfDrainingTransport: false);

                Assert.AreEqual(Budget, body.BytesRead);
                Assert.AreEqual(0, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void SelfDrainingTransport_RedirectBodyIsDisposedWithoutReading()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(
                    IntermediateBodyCountingSource.LargeBodyBytes, declaredLength: null);

                await FollowRedirectAsync(body, selfDrainingTransport: true);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(0, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        // The first hop answers 302 with the counting body; the redirect target answers 200. The
        // dispatch delegate stands in for a transport that sets no self-drain flag unless asked.
        private static async Task FollowRedirectAsync(IResponseBodySource redirectBody, bool selfDrainingTransport)
        {
            var dispatches = 0;
            DispatchFunc transport = async (req, handler, ctx, ct) =>
            {
                dispatches++;
                handler.OnRequestStart(req, ctx);
                if (req.Uri.AbsolutePath == "/start")
                {
                    var headers = new HttpHeaders();
                    headers.Set("Location", "https://example.test/next");
                    await handler.OnResponseStartAsync(302, headers, redirectBody, ctx).ConfigureAwait(false);
                    return;
                }

                await handler.OnResponseStartAsync(
                    200,
                    new HttpHeaders(),
                    new IntermediateBodyCountingSource(0, declaredLength: 0),
                    ctx).ConfigureAwait(false);
            };

            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/start"));
            var context = new RequestContext(request);
            if (selfDrainingTransport)
                context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            var recorder = new FinalResponseRecorder();
            await new RedirectInterceptor().Wrap(transport)(request, recorder, context, default);

            Assert.IsNull(recorder.Error);
            Assert.AreEqual(2, dispatches, "the redirect was followed");
            Assert.AreEqual(1, recorder.ResponseCount);
            Assert.AreEqual(200, recorder.StatusCode);
        }
    }
}
