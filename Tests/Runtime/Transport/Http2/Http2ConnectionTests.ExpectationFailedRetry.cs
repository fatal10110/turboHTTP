using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    // #391: an early 417 whose request RawSocketTransport repeats without Expect. End-to-end cases:
    // RawSocketTransportHttp2ConnectionManagementTests.Expect417.
    public partial class Http2ConnectionTests
    {
        /// <summary>
        /// The 417's body arrives after the stream was ended: it counts once against the connection window
        /// (RFC 9113 Section 6.9), is buffered nowhere, and the stream is reset exactly once.
        /// </summary>
        [Test]
        public void ExpectationFailedRetry_LateResponseBody_IsAccountedOnceAndNeverDelivered()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { ExpectContinueTimeoutMs = 30000 });
                var serverCodec = new Http2FrameCodec(serverStream);
                int windowBefore = ReadConnectionField<Http2ReceiveWindow>(conn, "_receiveWindow").Available;

                var handler = new CallbackCounter();
                var request = CreateExpectContinueUpload();
                var dispatch = conn.DispatchAsync(
                    request, handler, new RequestContext(request), cts.Token, cts.Token,
                    signalExpectationFailedRetry: true);

                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 417), cts.Token);
                var reset = await ReadDataOrResetAsync(serverCodec, cts.Token);
                Assert.AreEqual(Http2FrameType.RstStream, reset.Type, "the request body must not be sent");
                Assert.AreEqual((byte)Http2ErrorCode.Cancel, reset.Payload[3]);

                await TestHelpers.AssertThrowsAsync<ExpectationFailedRetrySignal>(
                    async () => await WithWatchdog(dispatch, cts.Token));

                // The PING acknowledgement proves that the read loop has processed the DATA before it.
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "nope", endStream: true), cts.Token);
                await serverCodec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    StreamId = 0,
                    Payload = new byte[8],
                    Length = 8
                }, cts.Token);
                int advertised = 0;
                while (true)
                {
                    var next = await serverCodec.ReadFrameAsync(16384, cts.Token);
                    if (next.Type == Http2FrameType.Ping)
                        break;

                    Assert.AreEqual(Http2FrameType.WindowUpdate, next.Type, "no second reset, DATA or GOAWAY");
                    Assert.AreEqual(0, next.StreamId, "the closed stream gets no credit");
                    advertised += (next.Payload[0] << 24) | (next.Payload[1] << 16) | (next.Payload[2] << 8) | next.Payload[3];
                }

                // Both ends agree: the 4 DATA bytes left the window once, only WINDOW_UPDATE gave credit back.
                Assert.AreEqual(
                    windowBefore - 4 + advertised, ReadConnectionField<Http2ReceiveWindow>(conn, "_receiveWindow").Available);
                Assert.AreEqual(0L, ReadConnectionField<Http2ReceiveWindow>(conn, "_receiveWindow").BufferedBytes);
                Assert.AreEqual(0, GetActiveStreams(conn).Count);
                Assert.AreEqual(0, handler.Count, "the handler never sees the 417");
                Assert.IsTrue(conn.AcceptsNewStreams);
                conn.Dispose();
            });
        }

        /// <summary>
        /// The 417 is processed while the HEADERS write is still in flight, before the dispatch starts its
        /// 100-continue wait (#1646): no body is sent and the reset follows the HEADERS.
        /// </summary>
        [Test]
        public void ExpectationFailedRetry_FinalResponseBeforeExpectWaitStarts_SendsNoBody()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                GatedWriteStream clientStream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { ExpectContinueTimeoutMs = 30000 },
                    wrapClientStream: inner => clientStream = new GatedWriteStream(inner));
                var serverCodec = new Http2FrameCodec(serverStream);

                var headersWriteHeld = clientStream.BlockWrite(_ => true);
                var handler = new CallbackCounter();
                var request = CreateExpectContinueUpload();
                var dispatch = conn.DispatchAsync(
                    request, handler, new RequestContext(request), cts.Token, cts.Token,
                    signalExpectationFailedRetry: true);
                await WithWatchdog(headersWriteHeld, cts.Token);
                int streamId = GetActiveStreams(conn).Keys.Single();

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(streamId, 417, endStream: true), cts.Token);
                await WaitForConditionAsync(() => GetActiveStreams(conn).Count == 0, cts.Token);
                clientStream.Release();

                var first = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Headers, first.Type);
                await AssertResetAsync(serverCodec, streamId, Http2ErrorCode.NoError, cts.Token);
                await TestHelpers.AssertThrowsAsync<ExpectationFailedRetrySignal>(
                    async () => await WithWatchdog(dispatch, cts.Token));
                Assert.AreEqual(0, handler.Count);
                conn.Dispose();
            });
        }

        /// <summary>
        /// The 417 meets a full control-frame queue: its reset cannot be queued and the connection fails
        /// (RFC 9113 Section 10.5). The stream has already left the active map, so only the 417 path itself
        /// can end the dispatch, while the other stream's DATA write is still held.
        /// </summary>
        [Test]
        public void ExpectationFailedRetry_ControlFrameQueueFull_StillEndsTheDispatch()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                GatedWriteStream clientStream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { ExpectContinueTimeoutMs = 30000 },
                    wrapClientStream: inner => clientStream = new GatedWriteStream(inner));
                var serverCodec = new Http2FrameCodec(serverStream);

                var handler = new CallbackCounter();
                var request = CreateExpectContinueUpload();
                var dispatch = conn.DispatchAsync(
                    request, handler, new RequestContext(request), cts.Token, cts.Token,
                    signalExpectationFailedRetry: true);
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);

                var dataHeld = clientStream.BlockWrite(
                    count => count == FrameHeaderBytes + ControlQueueBodyLength, holdUntilReleased: true);
                var otherRequest = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/other"))
                    .WithBody(new byte[ControlQueueBodyLength]);
                var other = conn.SendRequestAsync(otherRequest, new RequestContext(otherRequest), cts.Token).AsTask();
                await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                await WithWatchdog(dataHeld, cts.Token);

                // Fill the queue exactly: the reset of the 417 is the first frame past the bound.
                var pingPayload = new byte[8];
                for (int i = 0; i < Http2Connection.MaxQueuedControlFrames; i++)
                    await serverCodec.WriteFrameAsync(BuildControlQueuePing(pingPayload), cts.Token);
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 417), cts.Token);

                await TestHelpers.AssertThrowsAsync<ExpectationFailedRetrySignal>(
                    async () => await WithWatchdog(dispatch, cts.Token));
                await WaitForConditionAsync(() => !conn.IsAlive, cts.Token);
                Assert.IsFalse(other.IsCompleted, "the other stream's DATA write is still held");
                Assert.AreEqual(0, handler.Count, "the handler never sees the 417");

                clientStream.Release();
                await AssertTaskFailsWithin(other, cts.Token);
                conn.Dispose();
            });
        }

        /// <summary>
        /// A complete 417 closed the peer's side: DATA after it is a connection error of type STREAM_CLOSED
        /// (RFC 9113 Section 5.1), not DATA in flight after our own reset.
        /// </summary>
        [Test]
        public void ExpectationFailedRetry_DataAfterComplete417_IsStreamClosedConnectionError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { ExpectContinueTimeoutMs = 30000 });
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = CreateExpectContinueUpload();
                var dispatch = conn.DispatchAsync(
                    request, new CallbackCounter(), new RequestContext(request), cts.Token, cts.Token,
                    signalExpectationFailedRetry: true);
                var headers = await ReadFrameMatchingAsync(serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 417, endStream: true), cts.Token);
                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.NoError, cts.Token);
                await TestHelpers.AssertThrowsAsync<ExpectationFailedRetrySignal>(
                    async () => await WithWatchdog(dispatch, cts.Token));

                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "late", endStream: true), cts.Token);
                Assert.AreEqual(
                    (uint)Http2ErrorCode.StreamClosed, await Http2TestSync.ReadGoAwayErrorCodeAsync(serverCodec));
                await WaitForConditionAsync(() => !conn.IsAlive, cts.Token);
                conn.Dispose();
            });
        }

        /// <summary>One answer for the read loop (417) and the dispatch (100, wait timeout): the first wins.</summary>
        [Test]
        public void ExpectationFailedRetry_ClaimAndContinueSignal_FirstOneWins()
        {
            AssertAsync.Run(async () =>
            {
                var claimed = NewWaitingStream(signalExpectationFailedRetry: true);
                Assert.IsTrue(claimed.TryClaimExpectationFailedRetry());
                claimed.SignalExpectContinueContinue();
                Assert.IsFalse(await claimed.WaitForExpectContinueAsync(), "the body must not be sent");
                Assert.IsFalse(claimed.TryClaimExpectationFailedRetry());

                var continued = NewWaitingStream(signalExpectationFailedRetry: true);
                continued.SignalExpectContinueContinue();
                Assert.IsFalse(continued.TryClaimExpectationFailedRetry(), "the body goes out: the 417 is returned");
                Assert.IsTrue(await continued.WaitForExpectContinueAsync());

                var notRepeatable = NewWaitingStream(signalExpectationFailedRetry: false);
                Assert.IsFalse(notRepeatable.TryClaimExpectationFailedRetry());
                Assert.IsFalse(notRepeatable.WaitForExpectContinueAsync().IsCompleted, "the normal path signals the wait");
            });
        }

        [Test]
        public void ExpectationFailedRetry_ConnectionClosedMeanwhile_KeepsTheSignal()
        {
            var signal = new ExpectationFailedRetrySignal();
            Assert.AreSame(
                signal,
                Http2Connection.ClassifyDispatchFailure(signal, responseStarted: false, connectionClosed: true));
        }

        private static Http2Stream NewWaitingStream(bool signalExpectationFailedRetry)
        {
            var request = CreateExpectContinueUpload();
            var stream = new Http2Stream();
            stream.Initialize(1, request, new CallbackCounter(), new RequestContext(request), 65535, 65535, null);
            stream.EnableExpectContinueWait(signalExpectationFailedRetry);
            return stream;
        }

        private static T ReadConnectionField<T>(Http2Connection connection, string name)
        {
            var field = typeof(Http2Connection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, name);
            return (T)field.GetValue(connection);
        }

        private sealed class CallbackCounter : IHttpHandler
        {
            private int _count;

            public int Count => Volatile.Read(ref _count);

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                Interlocked.Increment(ref _count);
                body?.Abort();
                return default;
            }

            public void OnResponseError(UHttpException error, RequestContext context) =>
                Interlocked.Increment(ref _count);
        }
    }
}
