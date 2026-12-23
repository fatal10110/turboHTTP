using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Proxy;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #714: a connection is published before its peer answered. Only the request that dialed it may be lost
    /// to a peer that does not speak HTTP/2: every other request keeps its own connection, or waits for the
    /// SETTINGS ACK before it is sent when it could not be sent again.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        private const string AwaitAckEvent = "TransportH2AwaitSettingsAck";

        [TestCase("GET", false)]
        [TestCase("POST", false)]
        [TestCase("GET", true)]
        [TestCase("POST", true)]
        public void ParallelDials_SecondRequest_KeepsItsConnectionUntilTheFirstPeerAnswers(string method, bool firstPeerAnswers)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                var manager = GetManager(harness);
                var waiting = NewSignal();
                manager.WaitingForAcknowledgementForTest = () => waiting.TrySetResult(true);

                // The origin last negotiated HTTP/1.1: its requests dial in parallel.
                Assert.IsNull(manager.ClaimOrJoinColdDial(Host, Port, out var claim));
                manager.CompleteColdDial(ref claim, Http2ConnectionManager.ColdDialOutcome.NotHttp2);

                var answer = NewSignal();
                GatedWriteStream gate = null;
                Task held = null;
                var servedByFirst = new List<string>();
                harness.AddIdleConnection(
                    (codec, server, ct) => ServeRecordingAsync(codec, servedByFirst, ct),
                    null,
                    cts.Token,
                    async (server, ct) =>
                    {
                        await answer.Task;
                        if (!firstPeerAnswers)
                            server.Dispose();
                    },
                    inner =>
                    {
                        gate = new GatedWriteStream(inner);
                        held = gate.BlockWrite(_ => true);
                        return gate;
                    });
                var servedBySecond = new List<string>();
                harness.AddIdleConnection((codec, ct) => ServeRecordingAsync(codec, servedBySecond, ct), cts.Token);

                // Both requests have their own connection before the first one is published.
                var first = harness.SendAsync(HttpMethod.GET, "/first", null, cts.Token);
                await held;
                var second = method == "GET"
                    ? harness.SendAsync(HttpMethod.GET, "/second", null, cts.Token)
                    : harness.SendAsync(HttpMethod.POST, "/second", "body", cts.Token);
                await WaitForConditionAsync(() => IdlePooledConnections(harness) == 0, cts.Token);
                gate.Release();
                await WaitForConditionAsync(() => waiting.Task.IsCompleted, cts.Token);
                Assert.IsFalse(second.IsCompleted);
                answer.TrySetResult(true);

                await AssertOkAsync(second);
                if (firstPeerAnswers)
                {
                    await AssertOkAsync(first);
                    CollectionAssert.AreEquivalent(new[] { "/first", "/second" }, Snapshot(servedByFirst));
                    CollectionAssert.IsEmpty(Snapshot(servedBySecond), "one connection per origin");
                    return;
                }

                // It dialed the bad peer: it fails with the cause, or falls back to the second connection.
                var failure = await CaptureAsync(() => first);
                if (failure != null)
                    Assert.IsInstanceOf<UHttpException>(failure, failure.ToString());
                CollectionAssert.IsEmpty(Snapshot(servedByFirst));
                CollectionAssert.Contains(Snapshot(servedBySecond), "/second");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FailedDial_PostFallsBackToAnotherRequestsConnection_OnlyOnceItsPeerAnswered(bool peerAnswers)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                var publishFirst = NewSignal();
                var failSecond = NewSignal();
                var answer = NewSignal();
                using var origin = new ColdBurstOrigin(
                    async (n, ct) =>
                    {
                        if (n == 1)
                        {
                            await publishFirst.Task;
                            return;
                        }

                        await failSecond.Task;
                        throw new IOException("second dial refused");
                    },
                    maxConnectionsPerHost: 8,
                    async (n, server, ct) =>
                    {
                        await answer.Task;
                        if (!peerAnswers)
                        {
                            server.Dispose();
                            throw new IOException("closed by the test");
                        }
                    });
                var manager = GetManager(origin.Transport);
                Assert.IsNull(manager.ClaimOrJoinColdDial(Host, origin.Port, out var claim));
                manager.CompleteColdDial(ref claim, Http2ConnectionManager.ColdDialOutcome.NotHttp2);

                var first = origin.SendAsync("/first", cts.Token);
                await WaitForConditionAsync(() => origin.Handshakes == 1, cts.Token);
                var post = origin.SendAsync("/post", cts.Token, new byte[] { 1 });
                var context = origin.Contexts[1];
                await WaitForConditionAsync(() => origin.Handshakes == 2, cts.Token);
                publishFirst.TrySetResult(true);
                await WaitForConditionAsync(() => origin.Transport.HasHttp2Connection(Host, origin.Port), cts.Token);

                // The dial of the POST fails while the other connection has not been answered yet.
                failSecond.TrySetResult(true);
                await WaitForConditionAsync(() => HasEvent(context, AwaitAckEvent) || post.IsCompleted, cts.Token);
                Assert.IsTrue(HasEvent(context, "TransportH2DialFallback"));
                Assert.IsFalse(post.IsCompleted);
                answer.TrySetResult(true);

                if (peerAnswers)
                {
                    await AssertOkAsync(post);
                    await AssertOkAsync(first);
                    return;
                }

                // Nothing was sent, so its own dial failure is the cause.
                var failure = await CaptureAsync(() => post);
                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                StringAssert.Contains("second dial refused", failure.ToString());
                Assert.IsFalse(HasEvent(context, "TransportH2RequestSent"));
                Assert.IsInstanceOf<UHttpException>(await CaptureAsync(() => first));
            });
        }

        [Test]
        public void ExtraDial_PeerFailsThePreface_PostWasNeverSentToIt_AndCompletesOnTheSaturatedConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options
                {
                    PingInterval = TimeSpan.Zero,
                    MaxConnectionsPerOrigin = 2
                });

                var release = NewSignal();
                var oneStream = new byte[] { 0x00, 0x03, 0x00, 0x00, 0x00, 0x01 }; // MAX_CONCURRENT_STREAMS = 1
                var served = new List<string>();
                harness.AddIdleConnection((codec, server, ct) => ServeAsync(codec, async (c, request) =>
                {
                    lock (served)
                        served.Add(request.Method + " " + request.Path);
                    await release.Task;
                    await RespondAsync(c, request, ct);
                }, ct), oneStream, cts.Token);
                var badPeer = AddUnansweredConnection(harness, null, cts.Token);

                var get = harness.SendAsync(HttpMethod.GET, "/a", null, cts.Token);
                await WaitForConditionAsync(() => Snapshot(served).Length == 1 && AllAcknowledged(harness), cts.Token);

                var post = harness.SendAsync(HttpMethod.POST, "/b", "body", null, out var context, cts.Token);
                await WaitForConditionAsync(
                    () => HasEvent(context, AwaitAckEvent) || badPeer.Requests > 0, cts.Token);
                badPeer.Close.TrySetResult(true);
                await WaitForConditionAsync(() => QueuedRequests(harness) == 1 || post.IsCompleted, cts.Token);
                release.TrySetResult(true);

                await AssertOkAsync(get);
                await AssertOkAsync(post);
                Assert.AreEqual(0, badPeer.Requests);
                CollectionAssert.AreEqual(new[] { "GET /a", "POST /b" }, Snapshot(served));
                Assert.IsTrue(HasEvent(context, "TransportH2ExtraDialFallback"));
            });
        }

        /// <summary>
        /// The failed-dial rule is only for a connection the request dialed itself: this one ran on another
        /// request's connection, so it is replayed instead of failing with that dial's error.
        /// </summary>
        [Test]
        public void ExtraDial_PrefaceWriteFails_FallbackPeerFailsToo_GetIsReplayedNotFailedAsItsOwnDial()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options
                {
                    PingInterval = TimeSpan.Zero,
                    MaxConnectionsPerOrigin = 2
                });
                const int limit = Http2Connection.MaxConcurrentStreamsBeforeServerSettings;
                var badPeer = AddUnansweredConnection(harness, null, cts.Token);
                // The extra connection cannot write its preface.
                harness.AddIdleConnection(NeverServed, null, cts.Token, wrapClientStream: inner =>
                {
                    inner.Dispose();
                    return inner;
                });

                var open = new List<Task> { harness.SendAsync(HttpMethod.GET, "/0", null, cts.Token) };
                await WaitForConditionAsync(() => harness.Transport.HasHttp2Connection(Host, Port), cts.Token);
                for (int i = 1; i < limit; i++)
                    open.Add(harness.SendAsync(HttpMethod.GET, "/" + i, null, cts.Token));
                await WaitForConditionAsync(() => badPeer.Requests == limit, cts.Token);

                var get = harness.SendAsync(HttpMethod.GET, "/last", null, null, out var context, cts.Token);
                await WaitForConditionAsync(() => QueuedRequests(harness) == 1 || get.IsCompleted, cts.Token);
                Assert.IsTrue(HasEvent(context, "TransportH2ExtraDialFallback"));

                // The next connection is published only after the queued request has left the failed one.
                GatedWriteStream gate = null;
                var served = new List<string>();
                harness.AddIdleConnection(
                    (codec, server, ct) => ServeRecordingAsync(codec, served, ct), null, cts.Token,
                    wrapClientStream: inner =>
                    {
                        gate = new GatedWriteStream(inner);
                        gate.BlockWrite(_ => true);
                        return gate;
                    });
                badPeer.Close.TrySetResult(true);
                await WaitForConditionAsync(
                    () => HasEvent(context, "TransportH2RetryUnprocessed") || get.IsCompleted, cts.Token);
                gate.Release();

                await AssertOkAsync(get);
                CollectionAssert.Contains(Snapshot(served), "/last");
                await CaptureAsync(() => Task.WhenAll(open));
            });
        }

        [Test]
        public void ProxyTunnel_PeerFailsThePreface_JoinedPostIsSentOnlyOnTheNextTunnel()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness(new Http2Options
                {
                    PingInterval = TimeSpan.Zero,
                    EnableHttp2ThroughConnectTunnels = true
                });
                var proxy = new ProxySettings
                {
                    Address = new Uri("http://127.0.0.1:1"),
                    UseEnvironmentVariables = false
                };
                var metadata = new Dictionary<string, object>
                {
                    [RequestMetadataKeys.ProxySettings] = proxy,
                    [RequestMetadataKeys.AllowCleartext] = true
                };
                var keyHost = ProxyConnector.BuildTunnelProxyKeyHost("127.0.0.1", proxy);
                var tunnelKey = ProxyConnector.BuildConnectTunnelPoolKey(keyHost, 1, Host, Port);

                var badPeer = AddUnansweredConnection(harness, tunnelKey, cts.Token);
                var served = new List<string>();
                harness.AddIdleConnection(
                    (codec, server, ct) => ServeRecordingAsync(codec, served, ct), null, cts.Token, poolKey: tunnelKey);

                var dialing = harness.SendAsync(HttpMethod.GET, "/dialing", null, metadata, out _, cts.Token);
                await WaitForConditionAsync(() => badPeer.Requests == 1, cts.Token);
                var post = harness.SendAsync(HttpMethod.POST, "/post", "body", metadata, out var context, cts.Token);
                await WaitForConditionAsync(
                    () => HasEvent(context, AwaitAckEvent) || badPeer.Requests > 1, cts.Token);
                Assert.IsFalse(post.IsCompleted);
                badPeer.Close.TrySetResult(true);

                await AssertOkAsync(post);
                // It dialed the bad peer: it fails with the cause, or falls back to the next tunnel.
                var failure = await CaptureAsync(() => dialing);
                if (failure != null)
                    Assert.IsInstanceOf<UHttpException>(failure, failure.ToString());
                Assert.AreEqual(1, badPeer.Requests, "only the request that dialed it");
                CollectionAssert.Contains(Snapshot(served), "/post");
            });
        }

        /// <summary>A peer that reads the preface and requests, answers nothing and closes on <see cref="Close"/>.</summary>
        private sealed class UnansweredPeer
        {
            private int _requests;

            public readonly TaskCompletionSource<bool> Close = NewSignal();

            /// <summary>Request header blocks read so far.</summary>
            public int Requests => Volatile.Read(ref _requests);

            public async Task RunAsync(Stream server, CancellationToken ct)
            {
                var reading = ReadAsync(server, ct);
                await Close.Task;
                server.Dispose();
                await reading;
            }

            private async Task ReadAsync(Stream server, CancellationToken ct)
            {
                var preface = new byte[Http2Constants.ConnectionPreface.Length];
                int read = 0;
                while (read < preface.Length)
                {
                    int n = await server.ReadAsync(preface, read, preface.Length - read, ct);
                    if (n == 0)
                        throw new IOException("closed before the preface");
                    read += n;
                }

                var codec = new Http2FrameCodec(server);
                while (true)
                {
                    var frame = await codec.ReadFrameAsync(16384, ct); // throws once a side closed the stream
                    if (frame.Type == Http2FrameType.Headers)
                        Interlocked.Increment(ref _requests);
                }
            }
        }

        private static UnansweredPeer AddUnansweredConnection(Harness harness, string poolKey, CancellationToken token)
        {
            var peer = new UnansweredPeer();
            harness.AddIdleConnection(NeverServed, null, token, peer.RunAsync, poolKey: poolKey);
            return peer;
        }

        private static Task ServeRecordingAsync(Http2FrameCodec codec, List<string> served, CancellationToken ct) =>
            ServeAsync(codec, (c, request) =>
            {
                lock (served)
                    served.Add(request.Path);
                return RespondAsync(c, request, ct);
            }, ct);

        private static string[] Snapshot(List<string> served)
        {
            lock (served)
                return served.ToArray();
        }

        private static bool HasEvent(RequestContext context, string name) => context.Timeline.Any(e => e.Name == name);

        private static TaskCompletionSource<bool> NewSignal() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
