using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1956: a request that reuses an open HTTP/2 connection awaits the connection's own task, without the async
    /// methods a dialing request runs through. It keeps their rules.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [Test]
        public void WarmReuse_CallerProxyAuthorization_NeverInHeaderBlock()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                var received = new List<(string Name, string Value)>();
                harness.AddIdleConnection((codec, ct) => ServeRecordingHeadersAsync(codec, received, ct), cts.Token);
                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));

                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/reused"))
                    .WithHeader("Proxy-Authorization", "Basic dXNlcjpwYXNz")
                    .WithHeader("X-Kept", "yes");
                var context = new RequestContext(request);
                await AssertOkAsync(SendAsync(harness, request, context, cts.Token));

                Assert.IsTrue(HasEvent(context, "TransportH2Reuse"));
                lock (received)
                {
                    Assert.IsTrue(received.Any(h => h.Name == "x-kept"));
                    Assert.IsFalse(received.Any(h => h.Name == "proxy-authorization"), "it is for a proxy, never the origin");
                }
            });
        }

        /// <summary>A POST is not replayed, so no later connection lookup drops the lost connection instead.</summary>
        [Test]
        public void WarmReuse_ConnectionLost_IsEvictedBeforeTheHandlerHearsOfIt()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection(
                    (codec, server, ct) => ServeAsync(
                        codec,
                        (c, observed) =>
                        {
                            if (observed.Path == "/warm")
                                return RespondAsync(c, observed, ct);
                            server.Dispose();
                            return Task.CompletedTask;
                        },
                        ct),
                    null,
                    cts.Token);
                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));
                Assert.AreEqual(1, GetConnections(harness).Length);

                var request = new UHttpRequest(HttpMethod.POST, new Uri($"https://{Host}:{Port}/lost"));
                var context = new RequestContext(request);
                var handler = new ConnectionCountingHandler(harness);
                await harness.Transport.DispatchAsync(request, handler, context, cts.Token);

                Assert.IsTrue(HasEvent(context, "TransportH2Reuse"));
                Assert.AreEqual(1, RequestFailedCount(context));
                Assert.AreEqual(UHttpErrorType.NetworkError, handler.Error?.HttpError.Type);
                Assert.AreEqual(0, handler.ConnectionsAtError, "connections kept for reuse when the failure is reported");
            });
        }

        /// <summary>The origin asked for HTTP/1.1 (RFC 9113 Section 7), so an open HTTP/2 connection is not used.</summary>
        [Test]
        public void WarmReuse_OriginRequiresHttp11_IgnoresTheOpenConnection()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                int served = 0;
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(
                        codec,
                        (c, observed) =>
                        {
                            Interlocked.Increment(ref served);
                            return RespondAsync(c, observed, ct);
                        },
                        ct),
                    cts.Token);
                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));
                GetManager(harness).RememberHttp11Required(RouteKey.Direct(Host, Port));

                // Nothing listens on the port, so the HTTP/1.1 dial the request needs is refused.
                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/http11"));
                var context = new RequestContext(request);
                var handler = new ConnectionCountingHandler(harness);
                await harness.Transport.DispatchAsync(request, handler, context, cts.Token);

                Assert.IsFalse(HasEvent(context, "TransportH2Reuse"));
                Assert.IsTrue(HasEvent(context, "TransportConnecting"));
                Assert.IsNotNull(handler.Error);
                Assert.AreEqual(1, Volatile.Read(ref served), "requests on the HTTP/2 connection");
            });
        }

        /// <summary>The connection's dispatch reports a request it refuses through its task, never by throwing.</summary>
        [Test]
        public void ConnectionDispatch_InvalidRequestField_FaultsTheTask()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(codec, (c, observed) => RespondAsync(c, observed, ct), ct), cts.Token);
                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/warm", null, cts.Token));

                var request = new UHttpRequest(HttpMethod.GET, new Uri($"https://{Host}:{Port}/invalid"))
                    .WithHeader("Host", "not/an-authority");
                var dispatch = GetConnections(harness)[0].DispatchAsync(
                    request, new ConnectionCountingHandler(harness), new RequestContext(request), cts.Token);

                Assert.IsTrue(dispatch.IsFaulted);
                Assert.AreEqual(
                    UHttpErrorType.InvalidRequest, (dispatch.Exception?.InnerException as UHttpException)?.HttpError.Type);
                await AssertOkAsync(harness.SendAsync(HttpMethod.GET, "/after", null, cts.Token));
            });
        }

        private static async Task ServeRecordingHeadersAsync(
            Http2FrameCodec codec, List<(string Name, string Value)> received, CancellationToken ct)
        {
            var decoder = new HpackDecoder();
            while (true)
            {
                var frame = await codec.ReadFrameAsync(16384, ct);
                if (frame.Type != Http2FrameType.Headers)
                    continue;

                lock (received)
                    received.AddRange(decoder.Decode(frame.Payload, 0, frame.Length));
                await RespondAsync(codec, new ObservedRequest { StreamId = frame.StreamId, Method = "GET", Path = "/" }, ct);
            }
        }

        /// <summary>Reads how many connections the transport keeps, at the moment it reports a failure.</summary>
        private sealed class ConnectionCountingHandler : IHttpHandler
        {
            private readonly Harness _harness;

            public ConnectionCountingHandler(Harness harness)
            {
                _harness = harness;
            }

            public UHttpException Error { get; private set; }
            public int ConnectionsAtError { get; private set; } = -1;

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                body?.Abort();
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
                ConnectionsAtError = GetConnections(_harness).Length;
            }
        }
    }
}
