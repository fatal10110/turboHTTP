using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #717 through RawSocketTransport, on a virtual clock: an HTTP/2 connection closes after the pool's
    /// ConnectionIdleTimeout and leaves the manager, and a request that meets the close, or a connection that
    /// died while idle, goes to a new connection, one-shot bodies included.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        private static readonly TimeSpan MaintenanceTick = TimeSpan.FromSeconds(5);

        [Test]
        public void IdleClose_AfterThePoolIdleTimeout_LeavesTheManager_NextRequestUsesANewConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options { PingInterval = TimeSpan.Zero });
                var clock = UseVirtualClock(harness);
                for (int i = 0; i < 2; i++)
                {
                    harness.AddIdleConnection(
                        (codec, ct) => ServeAsync(codec, (c, request) => RespondAsync(c, request, ct), ct), cts.Token);
                }

                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));
                var idle = GetManager(harness).GetIfExists(Host, Port);
                await GoIdleAsync(idle, clock, cts.Token);
                Assert.AreSame(idle, GetManager(harness).GetIfExists(Host, Port), "still inside the idle timeout");

                clock.Advance(harness.Pool.ConnectionIdleTimeout);
                // No lookup for the origin: the closed connection leaves by itself.
                await WaitForConditionAsync(() => GetConnections(harness).Length == 0, cts.Token);
                Assert.IsFalse(idle.IsAlive);

                await AssertOkAsync(harness.SendAsync(HttpMethod.POST, "/after-idle", "x", cts.Token));
                Assert.AreNotSame(idle, GetManager(harness).GetIfExists(Host, Port));
            });
        }

        /// <summary>A response received completely but not read yet has no open stream; it survives the close.</summary>
        [Test]
        public void IdleClose_ReceivedBodyNotReadYet_StaysReadable()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options { PingInterval = TimeSpan.Zero });
                var clock = UseVirtualClock(harness);
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(codec, (c, request) => RespondAsync(c, request, ct), ct), cts.Token);

                var get = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/late-reader"));
                var handler = new RecordingHandler();
                await harness.Transport.DispatchAsync(get, handler, new RequestContext(get), cts.Token);
                var idle = GetManager(harness).GetIfExists(Host, Port);
                await GoIdleAsync(idle, clock, cts.Token);
                clock.Advance(harness.Pool.ConnectionIdleTimeout);
                await WaitForConditionAsync(() => GetConnections(harness).Length == 0, cts.Token);

                var body = new MemoryStream();
                var buffer = new byte[4];
                int read;
                while ((read = await handler.Body.ReadAsync(buffer, cts.Token)) > 0)
                    body.Write(buffer, 0, read);
                Assert.AreEqual("GET /late-reader", Encoding.ASCII.GetString(body.ToArray()));
                Assert.AreEqual(0, handler.ErrorCount);
                await handler.Body.DisposeAsync();
            });
        }

        /// <summary>
        /// The request chose the connection and waits for its reuse PING when the idle timeout closes it. A
        /// one-shot body was not opened yet, so it is sent, once, on the new connection.
        /// </summary>
        [Test]
        public void IdleClose_WhileARequestIsAboutToUseTheConnection_OneShotBodyGoesToANewConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options
                {
                    PingInterval = TimeSpan.Zero,
                    ReuseProbeIdleThreshold = ReuseThreshold
                });
                var clock = UseVirtualClock(harness);
                var pingSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                harness.AddIdleConnection(async (codec, ct) =>
                {
                    var request = await ReadRequestAsync(
                        codec, new HpackDecoder(), new System.Collections.Generic.Dictionary<int, ObservedRequest>(), ct);
                    await RespondAsync(codec, request, ct);
                    while ((await codec.ReadFrameAsync(16384, ct)).Type != Http2FrameType.Ping)
                    {
                    }

                    pingSeen.TrySetResult(true); // never acknowledged
                }, cts.Token);
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(codec, (c, request) => RespondAsync(c, request, ct), ct), cts.Token);

                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));
                var idle = GetManager(harness).GetIfExists(Host, Port);
                await GoIdleAsync(idle, clock, cts.Token);
                idle.BackdateInboundActivityForTest(ReuseThreshold);

                using var body = new NonSeekableBody(Encoding.ASCII.GetBytes("once"));
                var racing = SendOneShotAsync(harness, "/racing", body, cts.Token);
                await pingSeen.Task;
                clock.Advance(harness.Pool.ConnectionIdleTimeout);

                await AssertBodyAsync(racing, "POST /racing once");
                Assert.IsFalse(idle.IsAlive);
            });
        }

        [Test]
        public void MobileProbeThreshold_ConnectionDiedWhileIdle_OneShotBodyGoesToANewConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options
                {
                    PingInterval = TimeSpan.Zero,
                    PingTimeout = TimeSpan.FromMilliseconds(200),
                    ReuseProbeIdleThreshold = ReuseThreshold
                });
                // Neither peer acknowledges a PING; the first is silent after its answer.
                for (int i = 0; i < 2; i++)
                {
                    harness.AddIdleConnection(
                        (codec, ct) => ServeAsync(codec, (c, request) => RespondAsync(c, request, ct), ct), cts.Token);
                }

                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));
                var idle = GetManager(harness).GetIfExists(Host, Port);
                idle.BackdateInboundActivityForTest(ReuseThreshold);

                using var body = new NonSeekableBody(Encoding.ASCII.GetBytes("once"));
                await AssertBodyAsync(SendOneShotAsync(harness, "/after-drop", body, cts.Token), "POST /after-drop once");
                Assert.IsFalse(idle.IsAlive);
            });
        }

        [Test]
        public void ShouldRetryH2Request_OneShotBody_OnlyWhenTheRefusedAttemptDidNotOpenIt()
        {
            var error = new UHttpError(UHttpErrorType.NetworkError, "refused");
            using var body = new NonSeekableBody(new byte[1]);
            var post = new UHttpRequest(HttpMethod.POST, new Uri("https://example.com/")).WithStreamBody(body, 1, leaveOpen: true);

            Assert.IsFalse(RawSocketTransport.ShouldRetryH2Request(
                new Http2RetryableRequestException(error, requestNotProcessed: true), post, 0, CancellationToken.None));
            var unused = new Http2RetryableRequestException(error, requestNotProcessed: true, requestBodyUnused: true);
            Assert.IsTrue(RawSocketTransport.ShouldRetryH2Request(unused, post, 0, CancellationToken.None));
            Assert.IsFalse(RawSocketTransport.ShouldRetryH2Request(
                unused, post, RawSocketTransport.MaxH2UnprocessedRetries, CancellationToken.None));
        }

        // The mobile default, which the Editor does not compile in.
        private static readonly TimeSpan ReuseThreshold =
            TimeSpan.FromSeconds(PlatformConfig.MobileReuseProbeIdleThresholdSeconds);

        private static VirtualTimerClock UseVirtualClock(Harness harness)
        {
            var clock = new VirtualTimerClock();
            GetManager(harness).ConnectionTuningForTest = clock.Tune();
            return clock;
        }

        private static async Task GoIdleAsync(Http2Connection connection, VirtualTimerClock clock, CancellationToken ct)
        {
            await WaitForConditionAsync(
                () => connection.OpenStreamCount == 0 && clock.Pending(MaintenanceTick) == 1, ct);
            clock.Advance(MaintenanceTick);
            await WaitForConditionAsync(() => !connection.IsMaintenanceRunning && clock.PendingDelays == 1, ct);
        }

        private static Task<UHttpResponse> SendOneShotAsync(
            Harness harness, string path, Stream body, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri($"https://{Host}:{Port}{path}"))
                .WithStreamBody(body, 4, leaveOpen: true);
            return TransportDispatchHelper.CollectResponseAsync(
                harness.Transport.DispatchAsync, request, new RequestContext(request), ct);
        }
    }
}
