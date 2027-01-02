using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Unity.Mobile;

namespace TurboHTTP.Tests.Mobile
{
    /// <summary>
    /// #120: the requests of a client share one dictionary with the client's policy metadata. Adapting the timeout only
    /// reads the metadata, so it must not give the request a copy of its own.
    /// </summary>
    [TestFixture]
    public class AdaptiveInterceptorSharedMetadataTests
    {
        [Test]
        public void EnabledPolicy_LeavesAClientRequestOnTheSharedDefaults()
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(),
                DisposeTransport = true,
            });
            using var sent = client.Get("https://a-120.example/");
            using var untouched = client.Get("https://b-120.example/");
            var detector = new NetworkQualityDetector();
            for (int i = 0; i < 16; i++)
                detector.AddSample(new NetworkQualitySample(2000, 2000, true, true, 0, false));
            TimeoutOverride applied = null;
            var dispatch = new AdaptiveInterceptor(new AdaptivePolicy { Enable = true }, detector)
                .Wrap((request, handler, context, ct) =>
                {
                    applied = context.TimeoutOverride;
                    return Task.CompletedTask;
                });

            var send = dispatch(sent, NoOpHttpHandler.Instance, new RequestContext(sent), CancellationToken.None);

            Assert.AreEqual(TaskStatus.RanToCompletion, send.Status);
            Assert.IsNotNull(applied, "the policy must have adapted the timeout");
            Assert.AreSame(untouched.MetadataView, sent.MetadataView);
        }
    }
}
