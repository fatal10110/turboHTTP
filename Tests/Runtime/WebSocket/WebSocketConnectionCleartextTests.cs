using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1140: the cleartext policy (#85) is applied by the connection before any transport is called, so a custom
    /// <see cref="IWebSocketTransport"/> cannot open a ws:// connection, or an http:// proxy leg, that
    /// <see cref="WebSocketConnectionOptions.AllowCleartext"/> or the platform policy refuses.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketConnectionCleartextTests
    {
        private Func<string, bool> _savedPlatformPolicy;

        // CleartextTrafficPolicy.PlatformPolicy is process-wide: restore it even when a test body failed (#349).
        [SetUp]
        public void SetUp()
        {
            _savedPlatformPolicy = CleartextTrafficPolicy.PlatformPolicy;
            CleartextTrafficPolicy.PlatformPolicy = null;
        }

        [TearDown]
        public void TearDown()
        {
            CleartextTrafficPolicy.PlatformPolicy = _savedPlatformPolicy;
        }

        [Test]
        public void CustomTransport_WsUri_AllowCleartextFalse_RejectedBeforeTheTransport()
        {
            var transport = new RecordingTransport();
            var options = new WebSocketConnectionOptions { AllowCleartext = false };

            var ex = ConnectExpectingFailure(transport, new Uri("ws://example.test/chat"), options);

            Assert.AreEqual(WebSocketError.CleartextNotPermitted, ex.Error);
            Assert.IsFalse(ex.IsRetryable(), "a policy refusal is not retried");
            Assert.AreEqual(0, transport.ConnectCalls, "the custom transport is never called");
            StringAssert.DoesNotContain("example.test", ex.Message, "the message never contains the host (#309)");
        }

        [Test]
        public void CustomTransport_WsUri_PlatformPolicyRefusesHost_RejectedWithTheLookupHost()
        {
            var seen = new List<string>();
            CleartextTrafficPolicy.PlatformPolicy = host =>
            {
                lock (seen)
                    seen.Add(host);
                return false;
            };
            var transport = new RecordingTransport();
            var options = new WebSocketConnectionOptions { AllowCleartext = true };

            var ex = ConnectExpectingFailure(transport, new Uri("ws://[::1]:9/chat"), options);

            Assert.AreEqual(WebSocketError.CleartextNotPermitted, ex.Error);
            Assert.AreEqual(0, transport.ConnectCalls);
            lock (seen)
                CollectionAssert.AreEqual(new[] { "::1" }, seen, "the policy sees the lookup host, without IPv6 brackets (#368)");
        }

        [Test]
        public void CustomTransport_WssThroughHttpProxy_AllowCleartextFalse_RejectedBeforeTheTransport()
        {
            var transport = new RecordingTransport();
            var options = new WebSocketConnectionOptions
            {
                AllowCleartext = false,
                ProxySettings = new WebSocketProxySettings(new Uri("http://proxy.test:3128/")),
            };

            var ex = ConnectExpectingFailure(transport, new Uri("wss://example.test/chat"), options);

            Assert.AreEqual(WebSocketError.CleartextNotPermitted, ex.Error);
            StringAssert.Contains("proxy", ex.Message);
            Assert.AreEqual(0, transport.ConnectCalls);
        }

        [Test]
        public void CustomTransport_WssThroughHttpProxy_PlatformPolicyRefusesProxyHost_Rejected()
        {
            CleartextTrafficPolicy.PlatformPolicy = host => !string.Equals(host, "proxy.test", StringComparison.Ordinal);
            var transport = new RecordingTransport();
            var options = new WebSocketConnectionOptions
            {
                AllowCleartext = true,
                ProxySettings = new WebSocketProxySettings(new Uri("http://proxy.test:3128/")),
            };

            var ex = ConnectExpectingFailure(transport, new Uri("wss://example.test/chat"), options);

            Assert.AreEqual(WebSocketError.CleartextNotPermitted, ex.Error);
            Assert.AreEqual(0, transport.ConnectCalls);
        }

        [Test]
        public void CustomTransport_WssDirect_AllowCleartextFalse_ReachesTheTransport()
        {
            var transport = new RecordingTransport();
            var options = new WebSocketConnectionOptions { AllowCleartext = false };

            var ex = ConnectExpectingFailure(transport, new Uri("wss://example.test/chat"), options);

            Assert.AreEqual(1, transport.ConnectCalls, "wss:// without a proxy has no cleartext leg");
            Assert.AreNotEqual(WebSocketError.CleartextNotPermitted, ex.Error);
        }

        [Test]
        public void CustomTransport_ProxyBypassedForTarget_WssAllowCleartextFalse_ReachesTheTransport()
        {
            var transport = new RecordingTransport();
            var options = new WebSocketConnectionOptions
            {
                AllowCleartext = false,
                ProxySettings = new WebSocketProxySettings(
                    new Uri("http://proxy.test:3128/"),
                    bypassList: new[] { "example.test" }),
            };

            ConnectExpectingFailure(transport, new Uri("wss://example.test/chat"), options);

            Assert.AreEqual(1, transport.ConnectCalls, "a bypassed proxy is no cleartext leg");
        }

        private static WebSocketException ConnectExpectingFailure(
            RecordingTransport transport,
            Uri uri,
            WebSocketConnectionOptions options)
        {
            var client = new WebSocketClient(transport);
            try
            {
                // Safety bound only: every outcome here is decided before any I/O.
                return AssertAsync.ThrowsAsync<WebSocketException>(
                    () => client.ConnectAsync(uri, options, CancellationToken.None),
                    TimeSpan.FromSeconds(10));
            }
            finally
            {
                client.Dispose();
            }
        }

        /// <summary>A custom transport that records calls and fails every connect it receives.</summary>
        private sealed class RecordingTransport : IWebSocketTransport
        {
            private int _connectCalls;

            public int ConnectCalls => Volatile.Read(ref _connectCalls);

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                Interlocked.Increment(ref _connectCalls);
                return Task.FromException<Stream>(new IOException("recording transport: no connection"));
            }

            public void Dispose()
            {
            }
        }
    }
}
