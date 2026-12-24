using System;
using System.Collections.Generic;
using System.Net;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1452: the redaction policy alone controls the header redaction of <see cref="LoggingInterceptor"/>;
    /// the obsolete <c>redactSensitiveHeaders</c> flag maps to a policy without sensitive headers.
    /// </summary>
    public class LoggingRedactionPolicyOnlyTests
    {
        private const string RequestSecret = "request-s3cr3t";
        private const string ResponseSecret = "response-s3cr3t";
        private const string QuerySecret = "query-s3cr3t";

        // The calls without the flag are compiled without a CS0618 suppression: they must bind to the
        // constructor that is not obsolete, and must not be ambiguous.
        [TestCase(LoggingInterceptor.LogLevel.Minimal)]
        [TestCase(LoggingInterceptor.LogLevel.Standard)]
        [TestCase(LoggingInterceptor.LogLevel.Detailed)]
        public void HeadersAndUrlsAreRedactedByDefaultAtEveryLevel(LoggingInterceptor.LogLevel level)
        {
            var log = Capture(sink => new LoggingInterceptor(sink, level, true, true));

            Assert.That(log, Is.Not.Empty);
            Assert.That(log, Does.Not.Contain(RequestSecret));
            Assert.That(log, Does.Not.Contain(ResponseSecret));
            Assert.That(log, Does.Not.Contain(QuerySecret));
        }

        [Test]
        public void PolicyIsTheFifthArgumentAndNullMeansDefault()
        {
            var visible = Capture(sink => new LoggingInterceptor(
                sink, LoggingInterceptor.LogLevel.Detailed, true, false, RedactionPolicy.None));
            var redacted = Capture(sink => new LoggingInterceptor(
                sink, LoggingInterceptor.LogLevel.Detailed, true, false, null));

            Assert.That(visible, Does.Contain(RequestSecret).And.Contain(ResponseSecret).And.Contain(QuerySecret));
            Assert.That(redacted, Does.Not.Contain("s3cr3t"));
        }

        [Test]
        public void PolicyWithoutSensitiveHeadersKeepsHeaderValuesAndRedactsUrls()
        {
            var log = Capture(sink => new LoggingInterceptor(
                sink,
                LoggingInterceptor.LogLevel.Detailed,
                logHeaders: true,
                redactionPolicy: new RedactionPolicy(Array.Empty<string>())));

            AssertHeadersVisibleAndUrlsRedacted(log);
        }

#pragma warning disable CS0618 // the obsolete constructor is what these tests cover
        [Test]
        public void ObsoleteFlagFalseMapsToPolicyWithoutSensitiveHeaders()
        {
            var expected = Capture(sink => new LoggingInterceptor(
                sink,
                LoggingInterceptor.LogLevel.Minimal,
                redactionPolicy: new RedactionPolicy(Array.Empty<string>())));
            Assert.AreEqual(
                expected,
                Capture(sink => new LoggingInterceptor(
                    sink, LoggingInterceptor.LogLevel.Minimal, redactSensitiveHeaders: false)));

            AssertHeadersVisibleAndUrlsRedacted(Capture(sink => new LoggingInterceptor(
                sink, LoggingInterceptor.LogLevel.Detailed, true, false, false)));
            AssertHeadersVisibleAndUrlsRedacted(Capture(sink => new LoggingInterceptor(
                sink,
                LoggingInterceptor.LogLevel.Detailed,
                logHeaders: true,
                redactSensitiveHeaders: false,
                redactionPolicy: RedactionPolicy.Default.WithSensitiveHeaders("X-Other"))));
        }

        [Test]
        public void ObsoleteFlagFalseKeepsTheQueryRedactionOptOutOfThePolicy()
        {
            var log = Capture(sink => new LoggingInterceptor(
                sink,
                LoggingInterceptor.LogLevel.Detailed,
                true,
                false,
                false,
                RedactionPolicy.Default.WithQueryValueRedaction(false)));

            Assert.That(log, Does.Contain(RequestSecret).And.Contain(ResponseSecret).And.Contain(QuerySecret));
        }

        [Test]
        public void ObsoleteFlagTrueUsesThePolicyAsItIs()
        {
            Assert.That(
                Capture(sink => new LoggingInterceptor(
                    sink, LoggingInterceptor.LogLevel.Detailed, true, false, true)),
                Does.Not.Contain("s3cr3t"));
            AssertHeadersVisibleAndUrlsRedacted(Capture(sink => new LoggingInterceptor(
                sink,
                LoggingInterceptor.LogLevel.Detailed,
                true,
                false,
                true,
                new RedactionPolicy(Array.Empty<string>()))));
        }

        [Test]
        public void ObsoleteConstructorKeepsItsDefaultArguments()
        {
            Assert.DoesNotThrow(() => new LoggingInterceptor(redactSensitiveHeaders: false));

            // Standard level: a completion line with the elapsed time, no headers.
            var log = Capture(sink => new LoggingInterceptor(sink, redactSensitiveHeaders: false));
            Assert.That(log, Does.Contain(" completed in "));
            Assert.That(log, Does.Not.Contain("Headers:"));
        }
#pragma warning restore CS0618

        private static void AssertHeadersVisibleAndUrlsRedacted(string log)
        {
            Assert.That(log, Does.Contain("Authorization: Bearer " + RequestSecret));
            Assert.That(log, Does.Contain("X-Auth-Token: " + ResponseSecret));
            Assert.That(log, Does.Not.Contain(QuerySecret));
            Assert.That(log, Does.Contain("key=[REDACTED]"));
        }

        private static string Capture(Func<Action<string>, LoggingInterceptor> create)
        {
            var requestHeaders = new HttpHeaders();
            requestHeaders.Set("Authorization", "Bearer " + RequestSecret);
            var responseHeaders = new HttpHeaders();
            responseHeaders.Set("X-Auth-Token", ResponseSecret);
            responseHeaders.Set("Location", "https://api.example.com/next?key=" + QuerySecret);

            var transport = new MockTransport();
            transport.EnqueueResponse(HttpStatusCode.OK, responseHeaders);
            var request = new UHttpRequest(
                HttpMethod.GET,
                new Uri("https://api.example.com/items?key=" + QuerySecret),
                requestHeaders);

            var captured = new List<string>();
            var interceptor = create(captured.Add);
            AssertAsync.Run(async () =>
            {
                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { interceptor }, transport);
                await pipeline.ExecuteAsync(request, new RequestContext(request));
            });
            return string.Join("\n", captured);
        }
    }
}
