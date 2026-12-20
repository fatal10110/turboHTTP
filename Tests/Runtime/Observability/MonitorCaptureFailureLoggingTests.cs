using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Observability
{
    /// <summary>
    /// #1056: with no <see cref="MonitorInterceptor.DiagnosticLogger"/> (the default) a capture failure reaches
    /// the TurboHTTP diagnostics sink with type names only, and <see cref="MonitorInterceptor.HeaderValueTransform"/>
    /// runs after <see cref="RedactionPolicy"/>, so it only ever sees redacted values.
    /// </summary>
    [TestFixture]
    public class MonitorCaptureFailureLoggingTests
    {
        private const string SecretText = "https://example.test/?token=secret-123";

        private bool _savedCaptureEnabled;
        private bool _savedCaptureWithoutViewer;
        private List<string> _diagnostics;

        [SetUp]
        public void SetUp()
        {
            _savedCaptureEnabled = MonitorInterceptor.CaptureEnabled;
            _savedCaptureWithoutViewer = MonitorInterceptor.CaptureWithoutViewer;
            MonitorInterceptor.CaptureEnabled = true;
            MonitorInterceptor.CaptureWithoutViewer = true;
            MonitorInterceptor.RedactionPolicy = null;
            MonitorInterceptor.HeaderValueTransform = null;
            MonitorInterceptor.DiagnosticLogger = null;
            // ClearHistory also resets the capture-failure log throttle.
            MonitorInterceptor.ClearHistory();

            _diagnostics = new List<string>();
            var diagnostics = _diagnostics;
            TurboDiagnostics.SetSink(message =>
            {
                lock (diagnostics)
                    diagnostics.Add(message);
            });
        }

        [TearDown]
        public void TearDown()
        {
            TurboDiagnostics.ResetSink();
            MonitorInterceptor.HeaderValueTransform = null;
            MonitorInterceptor.DiagnosticLogger = null;
            MonitorInterceptor.RedactionPolicy = null;
            MonitorInterceptor.ClearHistory();
            MonitorInterceptor.CaptureEnabled = _savedCaptureEnabled;
            MonitorInterceptor.CaptureWithoutViewer = _savedCaptureWithoutViewer;
        }

        [Test]
        public void ThrowingSubscriber_WithoutDiagnosticLogger_ReachesTheDiagnosticSinkWithTypeNamesOnly()
        {
            AssertAsync.Run(async () =>
            {
                Assert.IsNull(MonitorInterceptor.DiagnosticLogger, "the default leaves DiagnosticLogger unset");

                Action<HttpMonitorEvent> badHandler = _ => throw new InvalidOperationException(SecretText);
                MonitorInterceptor.OnRequestCaptured += badHandler;
                try
                {
                    var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/data"));
                    var pipeline = new TestInterceptorPipeline(
                        new IHttpInterceptor[] { new MonitorInterceptor() },
                        new MockTransport());
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                }
                finally
                {
                    MonitorInterceptor.OnRequestCaptured -= badHandler;
                }

                var messages = new List<string>();
                lock (_diagnostics)
                {
                    foreach (var message in _diagnostics)
                    {
                        if (message.Contains("[Monitor]"))
                            messages.Add(message);
                    }
                }

                Assert.AreEqual(1, messages.Count, "the capture failure reaches the diagnostic sink once");
                Assert.That(messages[0], Does.Contain("Capture failure"));
                Assert.That(messages[0], Does.Contain(nameof(InvalidOperationException)));
                Assert.That(messages[0], Does.Not.Contain("secret-123"), "exception text never reaches the log");
                Assert.That(messages[0], Does.Not.Contain("example.test"), "exception text never reaches the log");
            });
        }

        [Test]
        public void DiagnosticLogger_WhenSet_ReceivesTheFailureInsteadOfTheSink()
        {
            AssertAsync.Run(async () =>
            {
                var logged = new List<string>();
                MonitorInterceptor.DiagnosticLogger = message =>
                {
                    lock (logged)
                        logged.Add(message);
                };

                Action<HttpMonitorEvent> badHandler = _ => throw new InvalidOperationException(SecretText);
                MonitorInterceptor.OnRequestCaptured += badHandler;
                try
                {
                    var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/data"));
                    var pipeline = new TestInterceptorPipeline(
                        new IHttpInterceptor[] { new MonitorInterceptor() },
                        new MockTransport());
                    await pipeline.ExecuteAsync(request, new RequestContext(request));
                }
                finally
                {
                    MonitorInterceptor.OnRequestCaptured -= badHandler;
                }

                Assert.AreEqual(1, logged.Count);
                Assert.That(logged[0], Does.Contain(nameof(InvalidOperationException)));
                Assert.That(logged[0], Does.Not.Contain("secret-123"));
                lock (_diagnostics)
                    Assert.AreEqual(0, _diagnostics.Count, "an explicit DiagnosticLogger replaces the default sink");
            });
        }

        [Test]
        public void HeaderValueTransform_RunsAfterTheRedactionPolicy()
        {
            AssertAsync.Run(async () =>
            {
                var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                MonitorInterceptor.HeaderValueTransform = (name, value) =>
                {
                    lock (seen)
                        seen[name] = value;
                    if (string.Equals(name, "X-Trace", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(SecretText);
                    return value;
                };

                var headers = new HttpHeaders();
                headers.Set("Authorization", "Bearer secret-token-123");
                headers.Set("X-Trace", "trace-1");
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/data"), headers);
                var pipeline = new TestInterceptorPipeline(
                    new IHttpInterceptor[] { new MonitorInterceptor() },
                    new MockTransport());
                await pipeline.ExecuteAsync(request, new RequestContext(request));

                lock (seen)
                {
                    Assert.AreEqual(
                        RedactionPolicy.RedactedValue,
                        seen["Authorization"],
                        "the transform receives the policy-redacted value, never the secret");
                }

                var history = new List<HttpMonitorEvent>();
                MonitorInterceptor.GetHistorySnapshot(history);
                Assert.AreEqual(1, history.Count);
                Assert.AreEqual(RedactionPolicy.RedactedValue, history[0].RequestHeaders["Authorization"]);
                Assert.AreEqual("trace-1", history[0].RequestHeaders["X-Trace"], "a throwing transform keeps the policy value");

                lock (_diagnostics)
                {
                    Assert.That(_diagnostics.Count, Is.GreaterThanOrEqualTo(1), "the transform failure is reported");
                    Assert.That(_diagnostics[0], Does.Not.Contain("secret-123"));
                }
            });
        }
    }
}
