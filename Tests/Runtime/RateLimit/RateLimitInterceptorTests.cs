using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.RateLimit;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.RateLimit
{
    /// <summary>Which bucket a request uses, and what happens when that is empty (#118).</summary>
    public class RateLimitInterceptorTests
    {
        private static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);

        [Test]
        public void PerHost_SeparatesHostsAndPorts_ButNotSchemes()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(1, TenSeconds));

                await sender.SendAsync("https://a.test/1").ConfigureAwait(false);
                await sender.AssertRefusedAsync("https://a.test/2").ConfigureAwait(false);
                await sender.AssertRefusedAsync("http://a.test/").ConfigureAwait(false);
                await sender.SendAsync("https://a.test:8443/").ConfigureAwait(false);
                await sender.SendAsync("https://b.test/").ConfigureAwait(false);

                Assert.AreEqual(3, sender.Transport.RequestCount);
            });
        }

        [Test]
        public void Global_SharesOneBucketAcrossHosts()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(1, TenSeconds, perHost: false));

                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                await sender.AssertRefusedAsync("https://b.test/").ConfigureAwait(false);
            });
        }

        [Test]
        public void KeySelector_GivesEachRouteItsBucket_OnEachHost()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(1, TenSeconds, keySelector: FirstSegment));

                await sender.SendAsync("https://a.test/search/1").ConfigureAwait(false);
                await sender.AssertRefusedAsync("https://a.test/search/2").ConfigureAwait(false);
                await sender.SendAsync("https://a.test/users/1").ConfigureAwait(false);
                await sender.SendAsync("https://b.test/search/1").ConfigureAwait(false);

                // The selector returns null for the root: no limit.
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
            });
        }

        [Test]
        public void KeySelector_WithoutPerHost_SharesTheRouteAcrossHosts()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(1, TenSeconds, perHost: false, keySelector: FirstSegment));

                await sender.SendAsync("https://a.test/search/1").ConfigureAwait(false);
                await sender.AssertRefusedAsync("https://b.test/search/1").ConfigureAwait(false);
                await sender.SendAsync("https://b.test/users/1").ConfigureAwait(false);
            });
        }

        [Test]
        public void Reject_FailsAtOnce_WithTheTimeOfTheNextToken()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(2, TenSeconds));
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                sender.Clock.Advance(TimeSpan.FromSeconds(2));

                var error = await sender.AssertRefusedAsync("https://a.test/").ConfigureAwait(false);

                Assert.AreEqual(TimeSpan.FromSeconds(3), error.RetryAfter);
                Assert.IsEmpty(sender.Clock.Delays);
                CollectionAssert.AreEqual(new[] { "RateLimitRejected" }, sender.LastEvents);

                sender.Clock.Advance(error.RetryAfter.Value);
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
            });
        }

        [Test]
        public void Rejection_NamesNeitherHostNorRoute()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(0, TenSeconds, keySelector: _ => "secret-key"));

                var error = await sender.AssertRefusedAsync("https://host-name.test/").ConfigureAwait(false);

                Assert.IsNull(error.RetryAfter);
                StringAssert.DoesNotContain("secret-key", error.ToString());
                StringAssert.DoesNotContain("host-name", error.ToString());
            });
        }

        [Test]
        public void Wait_SendsTheRequest_WhenItsTokenIsDue()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(WaitPolicy(TimeSpan.FromMinutes(1)));
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);

                var waiting = sender.SendAsync("https://a.test/");
                await sender.Clock.NextDelayAsync().ConfigureAwait(false);
                Assert.AreEqual(1, sender.Transport.RequestCount);

                sender.Clock.Advance(TenSeconds);
                await waiting.ConfigureAwait(false);

                Assert.AreEqual(2, sender.Transport.RequestCount);
                CollectionAssert.AreEqual(new[] { "RateLimitWaited", "RateLimitAcquired" }, sender.LastEvents);
            });
        }

        [Test]
        public void Wait_LongerThanMaxWaitTime_IsRefusedWithoutWaiting()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(WaitPolicy(TimeSpan.FromSeconds(9)));
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);

                var error = await sender.AssertRefusedAsync("https://a.test/").ConfigureAwait(false);

                Assert.AreEqual(TenSeconds, error.RetryAfter);
                Assert.IsEmpty(sender.Clock.Delays);
            });
        }

        [Test]
        public void Wait_LongerThanTheRequestTimeout_IsRefusedWithoutWaiting()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(WaitPolicy(TimeSpan.FromMinutes(1)));
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);

                await sender.AssertRefusedAsync("https://a.test/", timeout: TimeSpan.FromSeconds(9)).ConfigureAwait(false);
                Assert.IsEmpty(sender.Clock.Delays);
            });
        }

        [Test]
        public void Cancellation_EndsTheWait_AndACancelledRequestSpendsNoToken()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(WaitPolicy(TimeSpan.FromMinutes(1)));
                using var cts = new CancellationTokenSource();
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);

                var waiting = sender.SendAsync("https://a.test/", cancellationToken: cts.Token);
                await sender.Clock.NextDelayAsync().ConfigureAwait(false);
                cts.Cancel();
                await TokenBucketTests.ThrowsCancelledAsync(waiting).ConfigureAwait(false);

                sender.Clock.Advance(TenSeconds);
                await TokenBucketTests.ThrowsCancelledAsync(sender.SendAsync("https://a.test/", cancellationToken: cts.Token))
                    .ConfigureAwait(false);

                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                Assert.AreEqual(1, sender.Clock.Delays.Length, "The token was still there.");
            });
        }

        [Test]
        public void Dispose_EndsWaits_AndRefusesNewRequests()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(WaitPolicy(TimeSpan.FromMinutes(1)));
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                var waiting = sender.SendAsync("https://a.test/");
                await sender.Clock.NextDelayAsync().ConfigureAwait(false);

                sender.Interceptor.Dispose();
                sender.Interceptor.Dispose();

                await ThrowsDisposedAsync(waiting).ConfigureAwait(false);
                await ThrowsDisposedAsync(sender.SendAsync("https://b.test/")).ConfigureAwait(false);
            });
        }

        [Test]
        public void ExemptRequest_NeedsAndSpendsNoToken()
        {
            AssertAsync.Run(async () =>
            {
                var sender = new Sender(new RateLimitPolicy(1, TenSeconds));

                await sender.SendAsync("https://a.test/", exempt: true).ConfigureAwait(false);
                await sender.SendAsync("https://a.test/", exempt: false).ConfigureAwait(false);
                await sender.AssertRefusedAsync("https://a.test/").ConfigureAwait(false);
                await sender.SendAsync("https://a.test/", exempt: true).ConfigureAwait(false);

                Assert.IsEmpty(sender.LastEvents);
            });
        }

        [Test]
        public void WaitingRequest_HoldsNoConcurrencyPermit()
        {
            AssertAsync.Run(async () =>
            {
                using var limiter = new ConcurrencyLimiter(maxConnectionsPerHost: 1, maxTotalConnections: 1);
                using var concurrency = new ConcurrencyInterceptor(limiter);
                var sender = new Sender(WaitPolicy(TimeSpan.FromMinutes(1)), concurrency);
                await sender.SendAsync("https://a.test/").ConfigureAwait(false);
                var waiting = sender.SendAsync("https://a.test/");
                await sender.Clock.NextDelayAsync().ConfigureAwait(false);

                var lease = limiter.AcquireLeaseAsync("a.test");
                Assert.IsTrue(lease.IsCompleted);
                (await lease.ConfigureAwait(false)).Dispose();

                sender.Clock.Advance(TenSeconds);
                await waiting.ConfigureAwait(false);
            });
        }

        [Test]
        public void ParallelRequests_AreSentOnlyWithATokenEach()
        {
            AssertAsync.Run(async () =>
            {
                const int Tokens = 20;
                var sender = new Sender(new RateLimitPolicy(Tokens, TenSeconds));
                int refused = 0;

                await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
                {
                    try
                    {
                        await sender.SendAsync("https://a.test/" + i).ConfigureAwait(false);
                    }
                    catch (RateLimitExceededException)
                    {
                        Interlocked.Increment(ref refused);
                    }
                }))).ConfigureAwait(false);

                Assert.AreEqual(Tokens, sender.Transport.RequestCount);
                Assert.AreEqual(200 - Tokens, refused);
            });
        }

        private static RateLimitPolicy WaitPolicy(TimeSpan maxWaitTime)
        {
            return new RateLimitPolicy(1, TenSeconds, behaviorWhenLimited: RateLimitBehavior.Wait, maxWaitTime: maxWaitTime);
        }

        private static string FirstSegment(UHttpRequest request)
        {
            var segments = request.Uri.Segments;
            return segments.Length > 1 ? segments[1] : null;
        }

        private static async Task ThrowsDisposedAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (UHttpException ex) when (ex.InnerException is ObjectDisposedException)
            {
                return; // The pipeline wraps what an interceptor throws.
            }

            throw new AssertionException("Expected ObjectDisposedException.");
        }

        private sealed class Sender
        {
            private readonly TestInterceptorPipeline _pipeline;
            private volatile RequestContext _lastContext;

            internal Sender(RateLimitPolicy policy, params IHttpInterceptor[] inner)
            {
                Interceptor = new RateLimitInterceptor(policy, Clock);
                _pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { Interceptor }.Concat(inner).ToArray(), Transport);
            }

            internal RateLimitTestClock Clock { get; } = new RateLimitTestClock();
            internal RateLimitInterceptor Interceptor { get; }

            internal MockTransport Transport { get; } = new MockTransport((request, context, cancellationToken) =>
                Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK, new HttpHeaders(), Array.Empty<byte>(), context.Elapsed, request)));

            internal string[] LastEvents =>
                _lastContext.Timeline.Select(e => e.Name).Where(n => n.StartsWith("RateLimit", StringComparison.Ordinal)).ToArray();

            internal async Task SendAsync(
                string uri,
                bool? exempt = null,
                TimeSpan? timeout = null,
                CancellationToken cancellationToken = default)
            {
                using var request = new UHttpRequest(HttpMethod.GET, new Uri(uri), timeout: timeout);
                if (exempt.HasValue)
                    request.WithMetadata(RateLimitInterceptor.ExemptMetadataKey, exempt.Value);
                var context = new RequestContext(request);
                _lastContext = context;
                using var response = await _pipeline.ExecuteAsync(request, context, cancellationToken).ConfigureAwait(false);
            }

            internal async Task<RateLimitExceededException> AssertRefusedAsync(string uri, TimeSpan? timeout = null)
            {
                int sent = Transport.RequestCount;
                var error = await RateLimitPolicyTests.CatchAsync(() => SendAsync(uri, timeout: timeout)).ConfigureAwait(false);
                Assert.AreEqual(UHttpErrorType.LimitExceeded, error.HttpError.Type);
                Assert.AreEqual(sent, Transport.RequestCount);
                return error;
            }
        }
    }
}
