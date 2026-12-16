using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// HttpMetrics.RequestsByHost tracks at most HttpMetrics.MaxTrackedHosts hosts by name and counts
    /// the rest under HttpMetrics.OtherHostsKey, so its size is bounded however many hosts are requested (#1054).
    /// </summary>
    public class MetricsBoundsTests
    {
        private const int ExtraHosts = 50;

        [Test]
        public void RequestsByHost_MoreHostsThanCap_CountsRestUnderOtherKey()
        {
            Task.Run(async () =>
            {
                var middleware = new MetricsInterceptor();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, new MockTransport());
                var hostCount = HttpMetrics.MaxTrackedHosts + ExtraHosts;

                for (var i = 0; i < hostCount; i++)
                    await SendAsync(pipeline, "host" + i + ".example.com");

                // A host tracked before the cap keeps counting by name after it.
                await SendAsync(pipeline, "host0.example.com");
                // A host counted under the other key stays there.
                await SendAsync(pipeline, "host" + (hostCount - 1) + ".example.com");

                var byHost = middleware.Metrics.RequestsByHost;
                Assert.AreEqual(HttpMetrics.MaxTrackedHosts + 1, byHost.Count);
                Assert.AreEqual(2, byHost["host0.example.com"]);
                Assert.AreEqual(1, byHost["host" + (HttpMetrics.MaxTrackedHosts - 1) + ".example.com"]);
                Assert.IsFalse(byHost.ContainsKey("host" + HttpMetrics.MaxTrackedHosts + ".example.com"));
                Assert.AreEqual(ExtraHosts + 1, byHost[HttpMetrics.OtherHostsKey]);
                Assert.AreEqual(middleware.Metrics.TotalRequests, byHost.Values.Sum());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void RequestsByHost_ConcurrentDistinctHosts_StaysWithinBound()
        {
            Task.Run(async () =>
            {
                var middleware = new MetricsInterceptor();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, new MockTransport());
                const int requests = 1000;

                var tasks = new Task[requests];
                for (var i = 0; i < requests; i++)
                {
                    var host = "h" + i + ".example.com";
                    tasks[i] = Task.Run(() => SendAsync(pipeline, host));
                }

                await Task.WhenAll(tasks);

                var byHost = middleware.Metrics.RequestsByHost;
                Assert.AreEqual(HttpMetrics.MaxTrackedHosts + 1, byHost.Count);
                Assert.AreEqual(requests - HttpMetrics.MaxTrackedHosts, byHost[HttpMetrics.OtherHostsKey]);
                Assert.AreEqual(requests, byHost.Values.Sum());
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void Reset_ClearsOtherKeyAndRestartsHostCount()
        {
            Task.Run(async () =>
            {
                var middleware = new MetricsInterceptor();
                var pipeline = new TestInterceptorPipeline(new[] { middleware }, new MockTransport());

                for (var i = 0; i <= HttpMetrics.MaxTrackedHosts; i++)
                    await SendAsync(pipeline, "a" + i + ".example.com");
                Assert.IsTrue(middleware.Metrics.RequestsByHost.ContainsKey(HttpMetrics.OtherHostsKey));

                middleware.Reset();
                Assert.IsEmpty(middleware.Metrics.RequestsByHost);

                for (var i = 0; i < HttpMetrics.MaxTrackedHosts; i++)
                    await SendAsync(pipeline, "b" + i + ".example.com");

                var byHost = middleware.Metrics.RequestsByHost;
                Assert.AreEqual(HttpMetrics.MaxTrackedHosts, byHost.Count);
                Assert.IsFalse(byHost.ContainsKey(HttpMetrics.OtherHostsKey));
            }).GetAwaiter().GetResult();
        }

        private static async Task SendAsync(TestInterceptorPipeline pipeline, string host)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://" + host + "/"));
            await pipeline.ExecuteAsync(request, new RequestContext(request));
        }
    }
}
