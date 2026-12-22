using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// #1142: every WebSocket option that feeds <c>CancellationTokenSource.CancelAfter</c>, its constructor or
    /// <c>Task.Delay</c> is rejected above <see cref="int.MaxValue"/> milliseconds (the limit those APIs enforce on
    /// Mono and IL2CPP), so a value such as <see cref="TimeSpan.MaxValue"/> fails at configuration instead of
    /// faulting the keep-alive loop, the close handshake or the reconnect loop later.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketOptionsTimerLimitTests
    {
        private static readonly Uri TestUri = new Uri("ws://localhost/timer-limit");

        // Guard only: every await finishes long before this, it never synchronizes the test.
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

        private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(int.MaxValue);

        private static readonly string[] TimerOptions =
        {
            nameof(WebSocketConnectionOptions.CloseHandshakeTimeout),
            nameof(WebSocketConnectionOptions.HandshakeTimeout),
            nameof(WebSocketConnectionOptions.PingInterval),
            nameof(WebSocketConnectionOptions.PongTimeout),
            nameof(WebSocketConnectionOptions.ConnectTimeout)
        };

        [Test]
        public void MaxTimerDelay_IsIntMaxValueMilliseconds_AndEveryTimerApiAcceptsIt()
        {
            Assert.AreEqual(Limit, WebSocketConnectionOptions.MaxTimerDelay);

            using (var cts = new CancellationTokenSource(WebSocketConnectionOptions.MaxTimerDelay))
                cts.CancelAfter(WebSocketConnectionOptions.MaxTimerDelay);

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.IsTrue(Task.Delay(WebSocketConnectionOptions.MaxTimerDelay, canceled.Token).IsCanceled);
        }

        [Test]
        public void Validate_TimerOptionAtMaxValue_ThrowsArgumentOutOfRange(
            [ValueSource(nameof(TimerOptions))] string option)
        {
            var options = new WebSocketConnectionOptions();
            Set(options, option, TimeSpan.MaxValue);

            var error = Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
            Assert.AreEqual(option, error.ParamName);
        }

        [Test]
        public void Validate_TimerOptionOneTickAboveLimit_Throws_AtLimit_Accepted(
            [ValueSource(nameof(TimerOptions))] string option)
        {
            var above = new WebSocketConnectionOptions();
            Set(above, option, Limit + TimeSpan.FromTicks(1));
            Assert.AreEqual(option, Assert.Throws<ArgumentOutOfRangeException>(() => above.Validate()).ParamName);

            var atLimit = new WebSocketConnectionOptions();
            Set(atLimit, option, Limit);
            Assert.DoesNotThrow(() => atLimit.Validate());
        }

        [Test]
        public void Validate_OptionsThatNeverReachATimerUnclamped_AcceptMaxValue()
        {
            // IdleTimeout is clamped in its loop (ClampTimerDelay); MetricsUpdateInterval is compared with a
            // stopwatch, never scheduled. ConnectTimeout keeps Timeout.InfiniteTimeSpan.
            var options = new WebSocketConnectionOptions
            {
                IdleTimeout = TimeSpan.MaxValue,
                MetricsUpdateInterval = TimeSpan.MaxValue,
                ConnectTimeout = Timeout.InfiniteTimeSpan
            };

            Assert.DoesNotThrow(() => options.Validate());
        }

        [Test]
        public void ReconnectPolicy_MaxDelayAboveLimit_Throws_AtLimit_DelayFitsTaskDelay()
        {
            var maxValue = Assert.Throws<ArgumentOutOfRangeException>(() =>
                new WebSocketReconnectPolicy(maxDelay: TimeSpan.MaxValue));
            Assert.AreEqual("maxDelay", maxValue.ParamName);

            var oneTickAbove = Assert.Throws<ArgumentOutOfRangeException>(() =>
                new WebSocketReconnectPolicy(maxDelay: Limit + TimeSpan.FromTicks(1)));
            Assert.AreEqual("maxDelay", oneTickAbove.ParamName);

            var policy = new WebSocketReconnectPolicy(
                maxRetries: -1,
                initialDelay: Limit,
                maxDelay: Limit,
                backoffMultiplier: 2.0,
                jitterFactor: 1.0);

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                var delay = policy.ComputeDelay(attempt);
                Assert.LessOrEqual(delay, Limit);
                Assert.IsTrue(Task.Delay(delay, canceled.Token).IsCanceled);
            }
        }

        [Test]
        public void ConnectAsync_CloseHandshakeTimeoutMaxValue_RejectedBeforeTheTransportConnects()
        {
            using var transport = new CountingTransport();
            var connection = new WebSocketConnection();
            try
            {
                var options = new WebSocketConnectionOptions { CloseHandshakeTimeout = TimeSpan.MaxValue }
                    .AllowLoopbackCleartext();

                var error = AssertAsync.ThrowsAsync<ArgumentOutOfRangeException>(
                    () => connection.ConnectAsync(TestUri, transport, options, CancellationToken.None), Guard);

                Assert.AreEqual(nameof(WebSocketConnectionOptions.CloseHandshakeTimeout), error.ParamName);
                Assert.AreEqual(0, transport.Connects, "The transport connected with an invalid option.");
                Assert.AreNotEqual(WebSocketState.Open, connection.State);
                Assert.AreNotEqual(WebSocketState.Closing, connection.State);
            }
            finally
            {
                AssertAsync.Run(() => connection.DisposeAsync().AsTask(), Guard);
            }
        }

        [Test]
        public void CloseAsync_And_DisposeAsync_CloseHandshakeTimeoutAtLimit_CloseNormally()
        {
            AssertAsync.Run(async () =>
            {
                // CloseAsync: CloseCoreAsync and AwaitServerTransportCloseAsync arm CancelAfter with the limit.
                using (var peer = new InMemoryWebSocketPeer())
                {
                    var connection = new WebSocketConnection();
                    try
                    {
                        await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                            .ConfigureAwait(false);

                        await connection.CloseAsync(WebSocketCloseCode.NormalClosure, "bye", CancellationToken.None)
                            .ConfigureAwait(false);

                        Assert.AreEqual(WebSocketState.Closed, connection.State);
                        Assert.AreEqual(WebSocketCloseCode.NormalClosure, connection.CloseStatus?.Code);
                    }
                    finally
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                }

                // DisposeAsync: its budget (GetDisposeCloseBudget) builds a CancellationTokenSource from the limit.
                using (var peer = new InMemoryWebSocketPeer())
                {
                    var connection = new WebSocketConnection();
                    await connection.ConnectAsync(TestUri, peer, CreateOptions(), CancellationToken.None)
                        .ConfigureAwait(false);

                    await connection.DisposeAsync().ConfigureAwait(false);

                    Assert.AreEqual(WebSocketState.Closed, connection.State);
                    Assert.AreEqual(WebSocketCloseCode.NormalClosure, connection.CloseStatus?.Code,
                        "DisposeAsync aborted instead of completing the closing handshake.");
                }
            }, Guard);
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            return new WebSocketConnectionOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                CloseHandshakeTimeout = Limit,
                PingInterval = TimeSpan.Zero,
                IdleTimeout = TimeSpan.Zero
            }.AllowLoopbackCleartext();
        }

        private static void Set(WebSocketConnectionOptions options, string option, TimeSpan value)
        {
            switch (option)
            {
                case nameof(WebSocketConnectionOptions.CloseHandshakeTimeout):
                    options.CloseHandshakeTimeout = value;
                    break;
                case nameof(WebSocketConnectionOptions.HandshakeTimeout):
                    options.HandshakeTimeout = value;
                    break;
                case nameof(WebSocketConnectionOptions.PingInterval):
                    options.PingInterval = value;
                    break;
                case nameof(WebSocketConnectionOptions.PongTimeout):
                    options.PongTimeout = value;
                    break;
                case nameof(WebSocketConnectionOptions.ConnectTimeout):
                    options.ConnectTimeout = value;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(option), option, "Unknown timer option.");
            }
        }

        private sealed class CountingTransport : IWebSocketTransport
        {
            private int _connects;

            public int Connects => Volatile.Read(ref _connects);

            public Task<Stream> ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
            {
                Interlocked.Increment(ref _connects);
                return Task.FromException<Stream>(new InvalidOperationException("Not expected to connect."));
            }

            public void Dispose()
            {
            }
        }
    }
}
