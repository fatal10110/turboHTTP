using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// LoggingInterceptor levels match their documentation: Minimal logs URL and status only,
    /// Standard adds the elapsed time, and the status code appears once per response line (#1049).
    /// </summary>
    public class LoggingLevelTests
    {
        [Test]
        public void Minimal_LogsRequestAndStatusOnly()
        {
            var logs = Run(LoggingInterceptor.LogLevel.Minimal, new MockTransport());

            Assert.AreEqual(2, logs.Count, string.Join("\n", logs));
            Assert.AreEqual("[TurboHTTP] -> GET https://test.com/api", logs[0]);
            Assert.AreEqual("[TurboHTTP] <- GET https://test.com/api -> 200", logs[1]);
        }

        [Test]
        public void Standard_AddsElapsedTime_StatusOnce()
        {
            var logs = Run(LoggingInterceptor.LogLevel.Standard, new MockTransport());

            Assert.AreEqual(3, logs.Count, string.Join("\n", logs));
            Assert.AreEqual("[TurboHTTP] <- GET https://test.com/api -> 200", logs[1]);
            Assert.That(logs[2], Does.StartWith("[TurboHTTP] <= GET https://test.com/api completed in "));
            Assert.That(logs[2], Does.Contain("ms ("));
        }

        [Test]
        public void Minimal_ErrorLine_HasNoElapsedTime()
        {
            var transport = new MockTransport();
            transport.EnqueueError(new UHttpError(UHttpErrorType.NetworkError, "boom"));

            var logs = Run(LoggingInterceptor.LogLevel.Minimal, transport);

            var error = logs.Find(l => l.StartsWith("[TurboHTTP][ERROR]", StringComparison.Ordinal));
            Assert.IsNotNull(error, string.Join("\n", logs));
            Assert.AreEqual("[TurboHTTP][ERROR] X GET https://test.com/api -> ERROR\n  boom", error);
        }

        [Test]
        public void Standard_ErrorLine_HasElapsedTime()
        {
            var transport = new MockTransport();
            transport.EnqueueError(new UHttpError(UHttpErrorType.NetworkError, "boom"));

            var logs = Run(LoggingInterceptor.LogLevel.Standard, transport);

            var error = logs.Find(l => l.StartsWith("[TurboHTTP][ERROR]", StringComparison.Ordinal));
            Assert.IsNotNull(error, string.Join("\n", logs));
            Assert.That(error, Does.StartWith("[TurboHTTP][ERROR] X GET https://test.com/api -> ERROR ("));
            Assert.That(error, Does.EndWith("ms)\n  boom"));
        }

        private static List<string> Run(LoggingInterceptor.LogLevel level, MockTransport transport)
        {
            var logs = new List<string>();
            var middleware = new LoggingInterceptor(logs.Add, level);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com/api"));

            Task.Run(async () =>
            {
                var pipeline = new TestInterceptorPipeline(new IHttpInterceptor[] { middleware }, transport);
                try
                {
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                }
                catch (UHttpException)
                {
                    // Error-path tests check the logged error line.
                }
            }).GetAwaiter().GetResult();

            return logs;
        }
    }
}
