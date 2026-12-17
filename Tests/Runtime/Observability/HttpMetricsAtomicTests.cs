using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1048: the counters are read atomically through <see cref="HttpMetrics.Snapshot"/>, and the average
    /// response time is computed on read from the completion sum and count instead of being stored by racing
    /// completions (a completion that computed its average first could store it last, leaving it stale).
    /// </summary>
    [TestFixture]
    public class HttpMetricsAtomicTests
    {
        private const int Workers = 8;
        private const int CompletionsPerWorker = 2000;

        [Test]
        public void ConcurrentCompletions_AverageIsSumOverCount()
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new MetricsInterceptor();
                using var start = new ManualResetEventSlim(false);
                var workers = new Task[Workers];
                long expectedSum = 0;
                for (int w = 0; w < Workers; w++)
                {
                    // Worker w records (w + 1) * 10 ms each time, so every partial average differs from the
                    // final one and a stale stored average is visible.
                    var elapsed = TimeSpan.FromMilliseconds(10.0 * (w + 1));
                    expectedSum += (long)elapsed.TotalMilliseconds * (long)CompletionsPerWorker;
                    workers[w] = Task.Run(() =>
                    {
                        start.Wait();
                        for (int i = 0; i < CompletionsPerWorker; i++)
                            interceptor.RecordCompletion(elapsed);
                    });
                }

                start.Set();
                await Task.WhenAll(workers);

                var expectedAverage = (double)expectedSum / (Workers * CompletionsPerWorker);
                Assert.AreEqual(expectedAverage, interceptor.Metrics.GetAverageResponseTimeMs());
                Assert.AreEqual(expectedAverage, interceptor.Metrics.Snapshot().AverageResponseTimeMs);
            });
        }

        [Test]
        public void Snapshot_ReturnsCounterValues_AndResetClearsTheAverage()
        {
            AssertAsync.Run(async () =>
            {
                var interceptor = new MetricsInterceptor();
                var options = new UHttpClientOptions { Transport = new MockTransport(HttpStatusCode.OK) };
                options.Interceptors.Add(interceptor);
                using (var client = new UHttpClient(options))
                {
                    using (await client.Get("https://example.test/ok").SendBufferedAsync())
                    {
                    }
                }

                interceptor.RecordCompletion(TimeSpan.FromMilliseconds(40));

                var snapshot = interceptor.Metrics.Snapshot();
                Assert.AreEqual(1, snapshot.TotalRequests);
                Assert.AreEqual(1, snapshot.SuccessfulRequests);
                Assert.AreEqual(0, snapshot.FailedRequests);
                Assert.AreEqual(interceptor.Metrics.TotalBytesReceived, snapshot.TotalBytesReceived);
                Assert.AreEqual(interceptor.Metrics.TotalBytesSent, snapshot.TotalBytesSent);
                Assert.That(snapshot.AverageResponseTimeMs, Is.GreaterThan(0d));

                interceptor.Reset();

                var cleared = interceptor.Metrics.Snapshot();
                Assert.AreEqual(0, cleared.TotalRequests);
                Assert.AreEqual(0, cleared.SuccessfulRequests);
                Assert.AreEqual(0d, cleared.AverageResponseTimeMs);
                Assert.AreEqual(0d, interceptor.Metrics.GetAverageResponseTimeMs());
            });
        }
    }
}
