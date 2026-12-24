using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// BackgroundNetworkingPolicy.RequireReplayableBodyForQueue is obsolete (#1488): only the body's
    /// replayability decides whether an expired request is queued.
    /// </summary>
    [TestFixture]
    public class BackgroundReplayObsoleteOptionTests
    {
        [Test]
        public void Option_IsObsolete_AndPointsToTheBodyReplayability()
        {
            var property = typeof(BackgroundNetworkingPolicy).GetProperty("RequireReplayableBodyForQueue");
            Assert.IsNotNull(property);

            var obsolete = property.GetCustomAttribute<ObsoleteAttribute>();

            Assert.IsNotNull(obsolete);
            Assert.IsFalse(obsolete.IsError, "Existing callers must keep compiling.");
            StringAssert.Contains(
                nameof(UHttpRequestBody) + "." + nameof(UHttpRequestBody.Replayability),
                obsolete.Message);
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void Option_HasNoEffect_OnlyTheBodyDecides(bool option, bool replayableBody)
        {
            AssertAsync.Run(async () =>
            {
                var policy = new BackgroundNetworkingPolicy
                {
                    Enable = true,
                    QueueOnAppPause = true,
#pragma warning disable CS0618 // the obsolete option itself is under test
                    RequireReplayableBodyForQueue = option
#pragma warning restore CS0618
                };
                using var interceptor = new BackgroundNetworkingInterceptor(
                    policy,
                    new BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge());
                using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("upload"));
                using var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://example.test/state"));
                if (replayableBody)
                    request.WithBody(Encoding.UTF8.GetBytes("upload"));
                else
                    request.WithStreamBody(stream, contentLength: 6, leaveOpen: true);

                Exception failure = null;
                try
                {
                    await TransportDispatchHelper.CollectResponseAsync(
                        interceptor.Wrap((req, handler, ctx, ct) => throw new OperationCanceledException(ct)),
                        request,
                        new RequestContext(request),
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                if (replayableBody)
                    Assert.IsInstanceOf<BackgroundRequestQueuedException>(failure);
                else
                    Assert.IsInstanceOf<UHttpException>(failure);
                Assert.AreEqual(replayableBody ? 1 : 0, interceptor.Queued);
                Assert.AreEqual(replayableBody ? 0 : 1, interceptor.Dropped);
            });
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer)
            {
            }

            public override bool CanSeek => false;
        }
    }
}
