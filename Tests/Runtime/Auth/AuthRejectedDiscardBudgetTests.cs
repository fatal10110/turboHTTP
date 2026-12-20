using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Auth;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Tests.Middleware;

namespace TurboHTTP.Tests.Auth
{
    /// <summary>
    /// The body of a 401 that rejects the token and is retried with a replacement token is
    /// discarded within a byte budget, or handed to the transport's bounded self-drain (#1494).
    /// </summary>
    public class AuthRejectedDiscardBudgetTests
    {
        private const long Budget = ResponseBodyDiscardHelper.IntermediateBodyDiscardBudgetBytes;

        [Test]
        public void LargeChallengeBodyOfUnknownLength_ReadsAtMostTheBudget_ThenAborts()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(
                    IntermediateBodyCountingSource.LargeBodyBytes, declaredLength: null);

                await RejectThenAcceptAsync(body, selfDrainingTransport: false);

                Assert.That(body.BytesRead, Is.LessThanOrEqualTo(Budget + 1));
                Assert.That(body.BytesRead, Is.GreaterThan(0));
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void ChallengeBodyDeclaringLengthAboveBudget_IsAbortedWithoutReading()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(
                    IntermediateBodyCountingSource.LargeBodyBytes,
                    declaredLength: IntermediateBodyCountingSource.LargeBodyBytes);

                await RejectThenAcceptAsync(body, selfDrainingTransport: false);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(1, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void SmallChallengeBody_IsReadToItsEnd_AndNotAborted()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(512, declaredLength: null);

                await RejectThenAcceptAsync(body, selfDrainingTransport: false);

                Assert.AreEqual(512, body.BytesRead);
                Assert.AreEqual(0, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        [Test]
        public void SelfDrainingTransport_ChallengeBodyIsDisposedWithoutReading()
        {
            AssertAsync.Run(async () =>
            {
                var body = new IntermediateBodyCountingSource(
                    IntermediateBodyCountingSource.LargeBodyBytes, declaredLength: null);

                await RejectThenAcceptAsync(body, selfDrainingTransport: true);

                Assert.AreEqual(0, body.BytesRead);
                Assert.AreEqual(0, body.DrainAsyncCount);
                Assert.AreEqual(0, body.AbortCount);
                Assert.AreEqual(1, body.DisposeAsyncCount);
            });
        }

        // The first attempt answers 401 with the counting body; the retry with the replacement token
        // answers 200. The dispatch delegate stands in for a transport that sets no self-drain flag
        // unless asked.
        private static async Task RejectThenAcceptAsync(IResponseBodySource challengeBody, bool selfDrainingTransport)
        {
            var dispatches = 0;
            DispatchFunc transport = async (req, handler, ctx, ct) =>
            {
                dispatches++;
                handler.OnRequestStart(req, ctx);
                if (dispatches == 1)
                {
                    await handler.OnResponseStartAsync(401, new HttpHeaders(), challengeBody, ctx).ConfigureAwait(false);
                    return;
                }

                await handler.OnResponseStartAsync(
                    200,
                    new HttpHeaders(),
                    new IntermediateBodyCountingSource(0, declaredLength: 0),
                    ctx).ConfigureAwait(false);
            };

            var provider = new RotatingTokenProvider();
            var auth = new AuthInterceptor(provider, new AuthInterceptorOptions { RetryOnUnauthorized = true });
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.test/resource"));
            var context = new RequestContext(request);
            if (selfDrainingTransport)
                context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            var recorder = new FinalResponseRecorder();
            await auth.Wrap(transport)(request, recorder, context, default);

            Assert.IsNull(recorder.Error);
            Assert.AreEqual(2, dispatches, "the rejected request was retried");
            Assert.AreEqual(1, provider.InvalidateCount);
            Assert.AreEqual(1, recorder.ResponseCount);
            Assert.AreEqual(200, recorder.StatusCode);
        }

        private sealed class RotatingTokenProvider : IAuthTokenProvider, IAuthTokenInvalidator
        {
            private string _token = "token-1";

            public int InvalidateCount { get; private set; }

            public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
            {
                return Task.FromResult(_token);
            }

            public Task<string> InvalidateTokenAsync(string rejectedToken, CancellationToken cancellationToken = default)
            {
                InvalidateCount++;
                _token = "token-2";
                return Task.FromResult(_token);
            }
        }
    }
}
