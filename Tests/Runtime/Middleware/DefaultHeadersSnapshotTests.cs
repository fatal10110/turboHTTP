using System;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// Regression tests for #786: <see cref="DefaultHeadersInterceptor"/> copies the caller's
    /// <see cref="HttpHeaders"/> at construction, so later changes to that instance (from any thread,
    /// also while requests are dispatched) neither change nor break what the interceptor sends.
    /// </summary>
    [TestFixture]
    public class DefaultHeadersSnapshotTests
    {
        [Test]
        public void ChangesToSourceHeadersAfterConstruction_AreNotApplied()
        {
            AssertAsync.Run(async () =>
            {
                var defaults = new HttpHeaders();
                defaults.Set("X-Client", "v1");
                defaults.Add("X-Multi", "a");
                defaults.Add("X-Multi", "b");
                var interceptor = new DefaultHeadersInterceptor(defaults);

                defaults.Set("X-Client", "v2");
                defaults.Add("X-Multi", "c");
                defaults.Set("X-Late", "late");

                var transport = new MockTransport();
                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { interceptor }, transport);
                using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
                using (await pipeline.ExecuteAsync(request, new RequestContext(request)))
                {
                }

                Assert.AreEqual("v1", transport.LastRequest.Headers.Get("X-Client"));
                CollectionAssert.AreEqual(new[] { "a", "b" }, transport.LastRequest.Headers.GetValues("X-Multi"));
                Assert.IsFalse(transport.LastRequest.Headers.Contains("X-Late"));
            });
        }

        [Test]
        public void SourceHeadersMutatedDuringDispatch_DoNotAffectLaterDispatches()
        {
            AssertAsync.Run(async () =>
            {
                var defaults = new HttpHeaders();
                defaults.Set("X-Client", "v1");
                var interceptor = new DefaultHeadersInterceptor(defaults);

                // The app keeps changing its own instance while requests are in flight: every
                // transport call (the middle of a dispatch) rewrites, adds and removes names.
                int calls = 0;
                var transport = new MockTransport((req, ctx, ct) =>
                {
                    calls++;
                    defaults.Remove("X-Client");
                    defaults.Set("X-Client", "mutated-" + calls);
                    defaults.Set("X-Added-" + calls, "x");
                    return Task.FromResult(new UHttpResponse(
                        System.Net.HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), ctx.Elapsed, req));
                });

                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { interceptor }, transport);
                for (int i = 0; i < 3; i++)
                {
                    using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/" + i));
                    using (await pipeline.ExecuteAsync(request, new RequestContext(request)))
                    {
                    }

                    Assert.AreEqual("v1", transport.LastRequest.Headers.Get("X-Client"), "dispatch " + i);
                    Assert.IsFalse(transport.LastRequest.Headers.Contains("X-Added-1"), "dispatch " + i);
                }
            });
        }
    }
}
