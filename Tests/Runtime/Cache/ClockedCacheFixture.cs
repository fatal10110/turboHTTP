using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    // A cache interceptor in front of a counting origin, with its wall clock and monotonic clock both set by the test
    // (#471, #472, #489). The origin answers every request with the fields Respond returns plus a Date read from the
    // wall clock.
    internal sealed class ClockedCacheFixture
    {
        internal static readonly DateTime Start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        private long _wallTicks = Start.Ticks;
        private long _monotonic = 1000L * System.Diagnostics.Stopwatch.Frequency;
        private int _originCalls;

        internal ClockedCacheFixture(CachePolicy policy, Func<HttpHeaders> respond)
        {
            Cache = new CacheInterceptor(policy)
            {
                UtcNowProvider = () => new DateTime(Interlocked.Read(ref _wallTicks), DateTimeKind.Utc),
                MonotonicTimestampProvider = () => Interlocked.Read(ref _monotonic)
            };
            var transport = new MockTransport((request, context, cancellationToken) =>
            {
                Interlocked.Increment(ref _originCalls);
                var headers = respond();
                headers.Set("Date", WallNow.ToString("r", CultureInfo.InvariantCulture));
                return Task.FromResult(new UHttpResponse(
                    HttpStatusCode.OK,
                    headers,
                    Encoding.UTF8.GetBytes("body"),
                    TimeSpan.Zero,
                    request));
            });
            Pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { Cache }, transport);
        }

        internal CacheInterceptor Cache { get; }

        internal TestInterceptorPipeline Pipeline { get; }

        internal int OriginCalls => Volatile.Read(ref _originCalls);

        internal DateTime WallNow => new DateTime(Interlocked.Read(ref _wallTicks), DateTimeKind.Utc);

        internal void SetWall(DateTime utc)
        {
            Interlocked.Exchange(ref _wallTicks, utc.Ticks);
        }

        internal void AdvanceMonotonic(TimeSpan by)
        {
            Interlocked.Add(ref _monotonic, (long)(by.TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
        }

        internal static HttpHeaders Fields(params string[] nameValues)
        {
            var headers = new HttpHeaders();
            for (int i = 0; i < nameValues.Length; i += 2)
                headers.Add(nameValues[i], nameValues[i + 1]);
            return headers;
        }

        // Sends a GET and returns the response with the context it ran with. Waits for the background store of a
        // response the cache did not answer itself.
        internal async Task<(UHttpResponse Response, RequestContext Context)> SendAsync(
            string path = "/resource",
            params string[] requestFields)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://cache.test" + path));
            for (int i = 0; i < requestFields.Length; i += 2)
                request.Headers.Set(requestFields[i], requestFields[i + 1]);
            var context = new RequestContext(request);
            var response = await Pipeline.ExecuteAsync(request, context).ConfigureAwait(false);
            await DrainAsync().ConfigureAwait(false);
            return (response, context);
        }

        internal async Task DrainAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Cache.PendingMutationCount != 0)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail("Cache storage mutations did not drain.");
                await Task.Delay(5).ConfigureAwait(false);
            }
        }
    }
}
