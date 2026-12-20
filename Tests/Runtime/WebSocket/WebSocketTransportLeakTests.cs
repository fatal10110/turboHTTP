using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Resources <see cref="RawSocketWebSocketTransport"/> must not leave behind on a connect:
    /// an unusable TLS provider fails before any DNS lookup or socket, so nothing is left to close (#1090, fixed by
    /// #1433), and the DNS timeout timer is cancelled as soon as the lookup wins (#1092).
    /// </summary>
    [TestFixture]
    public sealed class WebSocketTransportLeakTests
    {
        private static readonly Uri SecureUri = new Uri("wss://leak-check.invalid/socket");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        [Test]
        public void Wss_TlsProviderOfWrongType_ThrowsArgumentException_BeforeDnsOrSocket()
        {
            int lookups = 0;
            using var transport = new RawSocketWebSocketTransport(TlsBackend.Auto, null, host =>
            {
                Interlocked.Increment(ref lookups);
                return Task.FromResult(new[] { IPAddress.Loopback });
            });
            var options = new WebSocketConnectionOptions { TlsProvider = new object() };

            var error = AssertAsync.ThrowsAsync<ArgumentException>(
                () => transport.ConnectAsync(SecureUri, options, CancellationToken.None), Guard);

            StringAssert.Contains(nameof(ITlsProvider), error.Message);
            Assert.AreEqual(0, Volatile.Read(ref lookups), "DNS (and so a socket) ran before the provider check.");
        }

        [Test]
        public void Wss_TlsBackendMissingFromBuild_IsInvalidRequest_BeforeDnsOrSocket()
        {
            var registered = TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(null);
            try
            {
                int lookups = 0;
                using var transport = new RawSocketWebSocketTransport(TlsBackend.Auto, null, host =>
                {
                    Interlocked.Increment(ref lookups);
                    return Task.FromResult(new[] { IPAddress.Loopback });
                });
                var options = new WebSocketConnectionOptions { TlsBackend = TlsBackend.BouncyCastle };

                var error = AssertAsync.ThrowsAsync<WebSocketException>(
                    () => transport.ConnectAsync(SecureUri, options, CancellationToken.None), Guard);

                Assert.AreEqual(WebSocketError.InvalidRequest, error.Error, error.ToString());
                Assert.AreEqual(0, Volatile.Read(ref lookups), "DNS (and so a socket) ran before the provider check.");
            }
            finally
            {
                TlsProviderSelector.ExchangeBouncyCastleProviderForTesting(registered);
            }
        }

        [Test]
        public void ResolveDns_LookupWins_CancelsTheTimeoutDelay()
        {
            AssertAsync.Run(async () =>
            {
                var lookup = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                var delayStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                var neverElapses = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var resolve = RawSocketWebSocketTransport.ResolveDnsAsync(
                    "dns-wins.invalid",
                    10000,
                    host => lookup.Task,
                    CancellationToken.None,
                    (timeoutMs, token) =>
                    {
                        Assert.AreEqual(10000, timeoutMs);
                        delayStarted.TrySetResult(token);
                        return neverElapses.Task;
                    });

                var delayToken = await delayStarted.Task.ConfigureAwait(false);
                Assert.IsTrue(delayToken.CanBeCanceled, "The timeout delay must run on its own cancellable token.");
                Assert.IsFalse(delayToken.IsCancellationRequested, "The delay was cancelled before the lookup ended.");

                var address = IPAddress.Parse("192.0.2.7");
                lookup.SetResult(new[] { address });
                var addresses = await resolve.ConfigureAwait(false);

                Assert.AreEqual(address, addresses[0]);
                Assert.IsTrue(delayToken.IsCancellationRequested, "The DNS timeout timer outlived the lookup (#1092).");
            }, Guard);
        }

        [Test]
        public void ResolveDns_DelayWins_IsDnsResolutionFailedWithTimeout()
        {
            var lookup = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            var error = AssertAsync.ThrowsAsync<WebSocketException>(
                () => RawSocketWebSocketTransport.ResolveDnsAsync(
                    "dns-slow.invalid",
                    50,
                    host => lookup.Task,
                    CancellationToken.None,
                    (timeoutMs, token) => Task.CompletedTask),
                Guard);

            Assert.AreEqual(WebSocketError.DnsResolutionFailed, error.Error, error.ToString());
            Assert.IsInstanceOf<TimeoutException>(error.InnerException);
            lookup.TrySetResult(Array.Empty<IPAddress>());
        }

        [Test]
        public void ResolveDns_CallerCanceled_ThrowsOperationCanceled()
        {
            var lookup = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(
                () => RawSocketWebSocketTransport.ResolveDnsAsync(
                    "dns-canceled.invalid",
                    10000,
                    host => lookup.Task,
                    cts.Token,
                    (timeoutMs, token) => Task.Delay(Timeout.Infinite, token)),
                Guard);

            lookup.TrySetResult(Array.Empty<IPAddress>());
        }
    }
}
