using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// The PING probe without a connection (#713; RFC 9113 Section 6.7). A test that expects an answer uses a
    /// timeout that never ends; one that expects none uses the shortest. The connection-level effects are in
    /// Http2ConnectionTests.ConnectionManagement and .IdleReuseProbe.
    /// </summary>
    [TestFixture]
    public sealed class Http2LivenessProbeTests
    {
        private static readonly TimeSpan Never = TimeSpan.FromHours(1);
        private static readonly TimeSpan AtOnce = TimeSpan.FromMilliseconds(1);

        [Test]
        public void Ack_AnswersThePingWhosePayloadItEchoes()
        {
            AssertAsync.Run(async () =>
            {
                var host = new Host();
                var probe = new Http2LivenessProbe(Never, TimeSpan.Zero, host);

                for (int i = 0; i < 2; i++)
                {
                    var cycle = probe.ProbeAsync(CancellationToken.None);
                    Ack(probe, host.Payloads[i]);
                    Assert.AreEqual(Http2Connection.LivenessCycleResult.Acknowledged, await cycle);
                }

                Assert.AreNotEqual(host.Payloads[0], host.Payloads[1]);
                Assert.AreEqual(0, host.CloseCount);
            });
        }

        [Test]
        public void Ack_WithAnotherPayload_IsNoAnswer()
        {
            AssertAsync.Run(async () =>
            {
                var host = new Host();
                var probe = new Http2LivenessProbe(AtOnce, TimeSpan.Zero, host);
                host.OnPing = () =>
                {
                    Ack(probe, 0);
                    Ack(probe, host.Payloads[0] - 1);
                    Ack(probe, host.Payloads[0] + 1);
                };

                Assert.AreEqual(
                    Http2Connection.LivenessCycleResult.TimedOut, await probe.ProbeAsync(CancellationToken.None));
            });
        }

        [Test]
        public void ConcurrentCallers_ShareOnePing_AndOneCancelledCallerLeavesItRunning()
        {
            AssertAsync.Run(async () =>
            {
                var host = new Host();
                var probe = new Http2LivenessProbe(Never, TimeSpan.Zero, host);
                using var cts = new CancellationTokenSource();

                var cancelled = probe.ProbeAsync(cts.Token);
                var waiting = probe.ProbeAsync(CancellationToken.None);
                cts.Cancel();
                await TestHelpers.AssertThrowsAsync<OperationCanceledException>(() => cancelled);
                Assert.IsFalse(waiting.IsCompleted);

                Ack(probe, host.Payloads[0]);
                Assert.AreEqual(Http2Connection.LivenessCycleResult.Acknowledged, await waiting);
                Assert.AreEqual(1, host.Payloads.Count);
            });
        }

        [Test]
        public void NoAnswer_ClosesTheConnectionOnce_BeforeTheResult()
        {
            AssertAsync.Run(async () =>
            {
                var host = new Host();
                var probe = new Http2LivenessProbe(AtOnce, TimeSpan.Zero, host);

                Assert.AreEqual(
                    Http2Connection.LivenessCycleResult.TimedOut, await probe.ProbeAsync(CancellationToken.None));

                Assert.AreEqual(1, host.CloseCount);
                Assert.AreEqual(UHttpErrorType.NetworkError, host.CloseError.HttpError.Type);
            });
        }

        [Test]
        public void AnyFrameSinceThePing_ProvesThePeerAlive()
        {
            AssertAsync.Run(async () =>
            {
                var host = new Host();
                var probe = new Http2LivenessProbe(AtOnce, TimeSpan.Zero, host);
                host.OnPing = probe.OnFrameReceived;

                Assert.AreEqual(
                    Http2Connection.LivenessCycleResult.PeerActive, await probe.ProbeAsync(CancellationToken.None));
                Assert.IsNull(host.CloseError);
            });
        }

        [Test]
        public void ReuseProbe_IsDueAfterTheThreshold_UntilTheNextFrame()
        {
            var threshold = TimeSpan.FromHours(1);
            var probe = new Http2LivenessProbe(Never, threshold, new Host());
            Assert.IsFalse(probe.IsDueBeforeReuse);

            probe.BackdateInboundActivityForTest(threshold);
            Assert.IsTrue(probe.IsDueBeforeReuse);

            probe.OnFrameReceived();
            Assert.IsFalse(probe.IsDueBeforeReuse);
        }

        [Test]
        public void ReuseProbe_WithoutAThreshold_IsNeverDue()
        {
            var probe = new Http2LivenessProbe(Never, TimeSpan.Zero, new Host());
            probe.BackdateInboundActivityForTest(TimeSpan.FromHours(1));

            Assert.IsFalse(probe.IsDueBeforeReuse);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReuseProbe_OnAConnectionThatClosed_RefusesTheRequestAsNotSent(bool resourcesReleased)
        {
            AssertAsync.Run(async () =>
            {
                var host = new Host { ResourcesReleased = resourcesReleased };
                var probe = new Http2LivenessProbe(Never, TimeSpan.FromHours(1), host);

                var reuse = probe.ProbeBeforeReuseAsync(CancellationToken.None);
                host.Close();

                var refused = await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(() => reuse);
                Assert.IsTrue(refused.RequestNotProcessed);
                Assert.IsNull(host.CloseError, "it was not the probe that closed it");
            });
        }

        private static void Ack(Http2LivenessProbe probe, long payload)
        {
            var bytes = new byte[8];
            for (int i = 7; i >= 0; i--, payload >>= 8)
                bytes[i] = (byte)payload;

            probe.OnPingAck(bytes);
        }

        private sealed class Host : Http2LivenessProbe.IHost
        {
            private readonly CancellationTokenSource _connection = new CancellationTokenSource();

            internal readonly List<long> Payloads = new List<long>();
            internal Action OnPing { get; set; }
            internal bool ResourcesReleased { get; set; }
            internal UHttpException CloseError { get; private set; }
            internal int CloseCount { get; private set; }

            internal void Close() => _connection.Cancel();

            public CancellationToken ConnectionToken => ResourcesReleased
                ? throw new ObjectDisposedException(nameof(CancellationTokenSource))
                : _connection.Token;

            public Task SendPingAsync(long payload)
            {
                Payloads.Add(payload);
                OnPing?.Invoke();
                return Task.CompletedTask;
            }

            public void CloseUnresponsive(UHttpException error)
            {
                CloseCount++;
                CloseError = error;
            }
        }
    }
}
