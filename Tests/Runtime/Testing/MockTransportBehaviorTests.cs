using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Mock deadline and cancellation (#1074), bounded capture (#1076), stream and factory body capture and
    /// matching (#1241), and MockHttpServer route publication (#1070).
    /// </summary>
    [TestFixture]
    public class MockTransportBehaviorTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        // ---- #1074: request.Timeout and the caller's token ----

        [Test]
        public void QueuedDelayLongerThanTimeout_ReportsTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                transport.EnqueueResponse(HttpStatusCode.OK, delay: TimeSpan.FromMinutes(10));
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/slow"))
                    .WithTimeout(TimeSpan.FromMilliseconds(50));
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "request", "error" }, handler.Events);
                Assert.AreEqual(UHttpErrorType.Timeout, handler.Error.HttpError.Type);
            }, Bound);
        }

        [Test]
        public void FallbackHandlerObservingToken_DeadlineReportsTimeout()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(
                    (Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>>)(async (req, ctx, ct) =>
                    {
                        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                        return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), null, ctx.Elapsed, req);
                    }));
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/hang"))
                    .WithTimeout(TimeSpan.FromMilliseconds(50));
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "request", "error" }, handler.Events);
                Assert.AreEqual(UHttpErrorType.Timeout, handler.Error.HttpError.Type);
            }, Bound);
        }

        [Test]
        public void FallbackHandlerIgnoringDeadline_TimeoutReportedBeforeDelivery()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport(
                    (Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>>)(async (req, ctx, ct) =>
                    {
                        try
                        {
                            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Swallows the deadline and answers anyway: the transport must not deliver it.
                        }

                        return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), null, ctx.Elapsed, req);
                    }));
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/late"))
                    .WithTimeout(TimeSpan.FromMilliseconds(50));
                var handler = new CallbackRecorder();

                await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None);

                CollectionAssert.AreEqual(new[] { "request", "error" }, handler.Events);
                Assert.AreEqual(UHttpErrorType.Timeout, handler.Error.HttpError.Type);
            }, Bound);
        }

        [Test]
        public void PreCancelledToken_ThrowsCancellationWithoutDelivering()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/cancelled"));
                var handler = new CallbackRecorder();

                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                    await transport.DispatchAsync(
                        request, handler, new RequestContext(request), new CancellationToken(true)));

                CollectionAssert.IsEmpty(handler.Events);
                Assert.AreEqual(0, transport.RequestCount);
            }, Bound);
        }

        [Test]
        public void CallerCancelsBeforeDelivery_ThrowsCancellation()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                var transport = new MockTransport(req =>
                {
                    // The caller gives up while the response is produced.
                    cts.Cancel();
                    return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), null, TimeSpan.Zero, req);
                });
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/late-cancel"));
                var handler = new CallbackRecorder();

                await TestHelpers.AssertThrowsInstanceOfAsync<OperationCanceledException>(async () =>
                    await transport.DispatchAsync(request, handler, new RequestContext(request), cts.Token));

                CollectionAssert.AreEqual(new[] { "request" }, handler.Events);
            }, Bound);
        }

        // ---- #1076: bounded capture ----

        [Test]
        public void Capture_DefaultCapacity_DropsOldest()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                Assert.AreEqual(MockTransport.DefaultCaptureCapacity, transport.CaptureCapacity);
                int total = MockTransport.DefaultCaptureCapacity + 10;

                for (int i = 0; i < total; i++)
                    await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/" + i)));

                var captured = transport.CapturedRequests;
                Assert.AreEqual(MockTransport.DefaultCaptureCapacity, captured.Count);
                Assert.AreEqual("/10", captured[0].Uri.AbsolutePath);
                Assert.AreEqual("/" + (total - 1), captured[captured.Count - 1].Uri.AbsolutePath);
                Assert.AreEqual(total, transport.RequestCount);
            }, Bound);
        }

        [Test]
        public void Capture_CustomCapacity_KeepsLastRequestsInOrder()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport { CaptureCapacity = 2 };

                for (int i = 1; i <= 3; i++)
                    await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/" + i)));

                var captured = transport.CapturedRequests;
                Assert.AreEqual(2, captured.Count);
                Assert.AreEqual("/2", captured[0].Uri.AbsolutePath);
                Assert.AreEqual("/3", captured[1].Uri.AbsolutePath);
                Assert.Throws<ArgumentOutOfRangeException>(() => transport.CaptureCapacity = 0);
            }, Bound);
        }

        [Test]
        public void Capture_Disabled_KeepsNoRequests()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport { CaptureRequests = false };

                await DispatchAsync(transport, new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/off"))
                    .WithBody("secret"));

                Assert.AreEqual(1, transport.RequestCount);
                CollectionAssert.IsEmpty(transport.CapturedRequests);
                Assert.IsNull(transport.LastRequest);
            }, Bound);
        }

        // ---- #1241: stream and factory bodies ----

        [Test]
        public void Capture_StreamBody_ExposesBytesAndLeavesBodyReadable()
        {
            AssertAsync.Run(async () =>
            {
                string handlerSaw = null;
                var transport = new MockTransport(
                    (Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>>)(async (req, ctx, ct) =>
                    {
                        handlerSaw = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                        return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), null, ctx.Elapsed, req);
                    }));
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes("stream-body"));
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/stream"))
                    .WithStreamBody(stream, stream.Length, leaveOpen: true);

                await DispatchAsync(transport, request);

                var captured = transport.CapturedRequests[0];
                Assert.AreEqual("stream-body", BodyText(captured));
                Assert.IsFalse(captured.Metadata.ContainsKey(MockTransport.CapturedBodyMetadataKey));
                Assert.AreEqual("stream-body", handlerSaw);
            }, Bound);
        }

        [Test]
        public void Capture_FactoryBody_ExposesBytes()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport();
                var payload = Encoding.UTF8.GetBytes("factory-body");
                using var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://example.test/factory"))
                    .WithBodyFactory(_ => new ValueTask<Stream>(new MemoryStream(payload, writable: false)));

                await DispatchAsync(transport, request);

                Assert.AreEqual("factory-body", BodyText(transport.LastRequest));
                Assert.AreEqual("factory-body", BodyText(transport.CapturedRequests[0]));
            }, Bound);
        }

        [Test]
        public void Capture_BodyOverLimit_IsTruncatedAndMarked()
        {
            AssertAsync.Run(async () =>
            {
                var transport = new MockTransport { MaxCapturedBodyBytes = 4 };
                using var request = new UHttpRequest(HttpMethod.PUT, new Uri("https://example.test/big"))
                    .WithBodyFactory(_ => new ValueTask<Stream>(
                        new MemoryStream(Encoding.UTF8.GetBytes("0123456789"), writable: false)));

                await DispatchAsync(transport, request);

                var captured = transport.CapturedRequests[0];
                Assert.AreEqual("0123", BodyText(captured));
                Assert.AreEqual(MockBodyCapture.Truncated, captured.Metadata[MockTransport.CapturedBodyMetadataKey]);
            }, Bound);
        }

        [Test]
        public void Capture_OneShotStreamBody_IsMarkedNotCapturedAndLeftForHandler()
        {
            AssertAsync.Run(async () =>
            {
                string handlerSaw = null;
                var transport = new MockTransport(
                    (Func<UHttpRequest, RequestContext, CancellationToken, Task<UHttpResponse>>)(async (req, ctx, ct) =>
                    {
                        handlerSaw = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                        return new UHttpResponse(HttpStatusCode.OK, new HttpHeaders(), null, ctx.Elapsed, req);
                    }));
                using var stream = new NonSeekableStream(Encoding.UTF8.GetBytes("once"));
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/once"))
                    .WithStreamBody(stream, 4, leaveOpen: true);

                await DispatchAsync(transport, request);

                var captured = transport.CapturedRequests[0];
                Assert.AreEqual(MockBodyCapture.NotCaptured, captured.Metadata[MockTransport.CapturedBodyMetadataKey]);
                Assert.AreEqual("once", handlerSaw);
            }, Bound);
        }

        [Test]
        public void Server_BodyPredicates_SeeStreamFactoryAndOneShotBodies()
        {
            AssertAsync.Run(async () =>
            {
                var server = new MockHttpServer();
                server.When(HttpMethod.POST, "/match")
                    .WithBody(bytes => Encoding.UTF8.GetString(bytes) == "hello")
                    .Respond(r => r.Status(HttpStatusCode.OK).Text("matched"));
                var transport = server.CreateTransport();

                var uri = new Uri("https://example.test/match");

                using var seekable = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
                using var streamRequest = new UHttpRequest(HttpMethod.POST, uri)
                    .WithStreamBody(seekable, seekable.Length, leaveOpen: true);
                using var factoryRequest = new UHttpRequest(HttpMethod.POST, uri)
                    .WithBodyFactory(_ => new ValueTask<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("hello"), writable: false)));
                using var oneShot = new NonSeekableStream(Encoding.UTF8.GetBytes("hello"));
                using var oneShotRequest = new UHttpRequest(HttpMethod.POST, uri).WithStreamBody(oneShot, 5, leaveOpen: true);
                using var other = new MemoryStream(Encoding.UTF8.GetBytes("other"));
                using var otherRequest = new UHttpRequest(HttpMethod.POST, uri).WithStreamBody(other, other.Length, leaveOpen: true);

                var streamResult = await DispatchAsync(transport, streamRequest);
                var factoryResult = await DispatchAsync(transport, factoryRequest);
                var oneShotResult = await DispatchAsync(transport, oneShotRequest);
                var otherResult = await DispatchAsync(transport, otherRequest);

                CollectionAssert.AreEqual(new[] { "request", "start:200", "data:7", "end" }, streamResult.Events);
                CollectionAssert.AreEqual(new[] { "request", "start:200", "data:7", "end" }, factoryResult.Events);
                CollectionAssert.AreEqual(new[] { "request", "start:200", "data:7", "end" }, oneShotResult.Events);
                Assert.AreEqual("start:404", otherResult.Events[1]);

                var history = server.GetHistory();
                Assert.AreEqual("hello", Encoding.UTF8.GetString(history[2].RequestBody));
                Assert.AreEqual("other", Encoding.UTF8.GetString(history[3].RequestBody));
            }, Bound);
        }

        [Test]
        public void Server_BodyOverLimit_HandlerSeesPrefixAndTruncation()
        {
            AssertAsync.Run(async () =>
            {
                var server = new MockHttpServer { MaxRequestBodyBytes = 3 };
                string seen = null;
                bool truncated = false;
                server.When(HttpMethod.POST, "/big").Respond(ctx =>
                {
                    seen = Encoding.UTF8.GetString(ctx.Body.Span);
                    truncated = ctx.IsBodyTruncated;
                    return new ValueTask<MockResponse>(new MockResponse());
                });

                using var oneShot = new NonSeekableStream(Encoding.UTF8.GetBytes("abcdef"));
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://example.test/big"))
                    .WithStreamBody(oneShot, 6, leaveOpen: true);
                using var response = await server.DispatchAsync(request, new RequestContext(request));

                Assert.AreEqual("abc", seen);
                Assert.IsTrue(truncated);
            }, Bound);
        }

        [Test]
        public void Server_ThroughTransport_BodyOverLimit_AppliesServerCap()
        {
            AssertAsync.Run(async () =>
            {
                // MockTransport captures up to its own (larger) cap and shares that capture with the server;
                // the server must still apply MaxRequestBodyBytes to predicates, handlers and history.
                var server = new MockHttpServer { MaxRequestBodyBytes = 3 };
                var predicateSeen = new List<string>();
                var handlerSeen = new List<string>();
                var truncatedSeen = new List<bool>();
                server.When(HttpMethod.POST, "/big")
                    .WithBody(bytes =>
                    {
                        predicateSeen.Add(Encoding.UTF8.GetString(bytes));
                        return true;
                    })
                    .Respond(ctx =>
                    {
                        handlerSeen.Add(Encoding.UTF8.GetString(ctx.Body.Span));
                        truncatedSeen.Add(ctx.IsBodyTruncated);
                        return new ValueTask<MockResponse>(new MockResponse());
                    });
                var transport = server.CreateTransport();
                var uri = new Uri("https://example.test/big");

                using var seekable = new MemoryStream(Encoding.UTF8.GetBytes("abcdef"));
                using var streamRequest = new UHttpRequest(HttpMethod.POST, uri)
                    .WithStreamBody(seekable, seekable.Length, leaveOpen: true);
                using var factoryRequest = new UHttpRequest(HttpMethod.POST, uri)
                    .WithBodyFactory(_ => new ValueTask<Stream>(
                        new MemoryStream(Encoding.UTF8.GetBytes("abcdef"), writable: false)));

                await DispatchAsync(transport, streamRequest);
                await DispatchAsync(transport, factoryRequest);

                CollectionAssert.AreEqual(new[] { "abc", "abc" }, predicateSeen);
                CollectionAssert.AreEqual(new[] { "abc", "abc" }, handlerSeen);
                CollectionAssert.AreEqual(new[] { true, true }, truncatedSeen);
                var history = server.GetHistory();
                Assert.AreEqual(2, history.Count);
                Assert.AreEqual("abc", Encoding.UTF8.GetString(history[0].RequestBody));
                Assert.AreEqual("abc", Encoding.UTF8.GetString(history[1].RequestBody));
            }, Bound);
        }

        // ---- #1070: route publication ----

        [Test]
        public void Route_NotPublishedUntilRespond()
        {
            AssertAsync.Run(async () =>
            {
                var server = new MockHttpServer();
                var transport = server.CreateTransport();
                var builder = server.When(HttpMethod.GET, "/staged");

                // A route without Respond is not published: no default 200 route answers (#1070).
                var before = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/staged")));
                Assert.AreEqual("start:404", before.Events[1]);

                builder.WithHeader("X-Test", value => value == "1");
                var stillStaged = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/staged"))
                    .WithHeader("X-Test", "1"));
                Assert.AreEqual("start:404", stillStaged.Events[1]);

                builder.Respond(r => r.Status(HttpStatusCode.Accepted));
                var withoutHeader = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/staged")));
                var withHeader = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/staged"))
                    .WithHeader("X-Test", "1"));

                Assert.AreEqual("start:404", withoutHeader.Events[1]);
                Assert.AreEqual("start:202", withHeader.Events[1]);
            }, Bound);
        }

        [Test]
        public void Route_BuilderCallsAfterRespond_RepublishAndRemovedRouteStaysRemoved()
        {
            AssertAsync.Run(async () =>
            {
                var server = new MockHttpServer();
                var transport = server.CreateTransport();
                var builder = server.When(HttpMethod.GET, "/once")
                    .Respond(r => r.Status(HttpStatusCode.OK))
                    .Times(1);

                var first = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/once")));
                var second = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/once")));
                Assert.AreEqual("start:200", first.Events[1]);
                Assert.AreEqual("start:404", second.Events[1]);

                // A later non-Times change keeps the exhausted count; a removed route is not brought back.
                builder.Priority(2);
                var third = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/once")));
                Assert.AreEqual("start:404", third.Events[1]);

                builder.Times(1);
                Assert.IsTrue(server.RemoveRoute(builder.RouteId));
                builder.Priority(3);
                var fourth = await DispatchAsync(transport, new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/once")));
                Assert.AreEqual("start:404", fourth.Events[1]);
            }, Bound);
        }

        [Test]
        public void Route_MatchersRunOutsideServerLock()
        {
            AssertAsync.Run(async () =>
            {
                var server = new MockHttpServer();
                bool otherThreadEntered = false;
                server.When(HttpMethod.GET, "/lock")
                    .WithHeader("X-Probe", _ =>
                    {
                        // Another thread takes the server lock; it can finish only when the matcher does
                        // not run under that lock.
                        var probe = new Thread(() => server.GetHistory());
                        probe.Start();
                        otherThreadEntered = probe.Join(TimeSpan.FromSeconds(10));
                        return true;
                    })
                    .Respond(r => r.Status(HttpStatusCode.OK));

                var result = await DispatchAsync(server.CreateTransport(), new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/lock"))
                    .WithHeader("X-Probe", "1"));

                Assert.IsTrue(otherThreadEntered, "The matcher ran while the server lock was held.");
                Assert.AreEqual("start:200", result.Events[1]);
            }, Bound);
        }

        // ---- helpers ----

        private static async Task<CallbackRecorder> DispatchAsync(IHttpTransport transport, UHttpRequest request)
        {
            var handler = new CallbackRecorder();
            await transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None)
                .ConfigureAwait(false);
            return handler;
        }

        private static string BodyText(UHttpRequest captured)
        {
            Assert.IsNotNull(captured);
            Assert.IsTrue(captured.TryGetBufferedContent(out var body));
            return Encoding.UTF8.GetString(body.Span);
        }

        private static async Task<string> ReadBodyAsync(UHttpRequest request, CancellationToken ct)
        {
            using (var session = await request.Content.OpenReadSessionAsync(ct).ConfigureAwait(false))
            using (var reader = new StreamReader(session.Stream, Encoding.UTF8, false, 1024, leaveOpen: true))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        private sealed class NonSeekableStream : MemoryStream
        {
            public NonSeekableStream(byte[] buffer)
                : base(buffer, writable: false)
            {
            }

            public override bool CanSeek => false;
        }

        private sealed class CallbackRecorder : IHttpHandler
        {
            public List<string> Events { get; } = new List<string>();
            public UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
                Events.Add("request");
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                Events.Add("start:" + statusCode);
                if (body != null && body.TryGetBufferedData(out var buffered) && !buffered.IsEmpty)
                    Events.Add("data:" + buffered.Length);

                Events.Add("end");
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
                Events.Add("error");
            }
        }
    }
}
