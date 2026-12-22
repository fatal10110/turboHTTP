using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #686: the read loop never waits for _writeLock. Control frames it produces (SETTINGS ACK, PING
    /// ACK, WINDOW_UPDATE, RST_STREAM) go to a bounded queue drained by the current or next lock
    /// holder, so a DATA write held by TCP back-pressure does not stop inbound processing.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        // Distinct from every HEADERS block these requests produce, so only the DATA payload is held.
        private const int ControlQueueBodyLength = 777;

        [Test]
        public void ControlFrameQueue_DataWriteHeld_PingIsReadAndLaterFramesProcessed()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // Request B waits for its response while A's upload holds the write lock.
                var requestB = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/b"));
                var taskB = conn.SendRequestAsync(requestB, new RequestContext(requestB), cts.Token).AsTask();
                var headersB = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Headers, headersB.Type);

                var dataHeld = gate.BlockWrite(count => count == FrameHeaderBytes + ControlQueueBodyLength, holdUntilReleased: true);
                var requestA = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/a"))
                    .WithBody(new byte[ControlQueueBodyLength]);
                var taskA = conn.SendRequestAsync(requestA, new RequestContext(requestA), cts.Token).AsTask();
                var headersA = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Headers, headersA.Type);
                await WithWatchdog(dataHeld, cts.Token);

                // The DATA payload write holds _writeLock. A PING, then B's response: the read loop
                // must get past the PING (its ACK is queued) to complete B.
                var pingPayload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
                await serverCodec.WriteFrameAsync(BuildControlQueuePing(pingPayload), cts.Token);
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headersB.StreamId, 200, endStream: true), cts.Token);

                var responseB = await WithWatchdogResult(taskB, cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, responseB.StatusCode);
                Assert.IsFalse(taskA.IsCompleted, "A's DATA write is still held");

                // The holder writes the queued ACK when it releases the lock: after its DATA frame.
                gate.Release();
                var data = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Data, data.Type);
                Assert.AreEqual(headersA.StreamId, data.StreamId);
                Assert.AreEqual(ControlQueueBodyLength, data.Length);

                var ack = await serverCodec.ReadFrameAsync(16384, cts.Token);
                Assert.AreEqual(Http2FrameType.Ping, ack.Type);
                Assert.IsTrue(ack.HasFlag(Http2FrameFlags.Ack));
                CollectionAssert.AreEqual(pingPayload, ack.Payload.Take(ack.Length).ToArray());

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headersA.StreamId, 200, endStream: true), cts.Token);
                Assert.AreEqual(HttpStatusCode.OK, (await WithWatchdogResult(taskA, cts.Token)).StatusCode);

                conn.Dispose();
            });
        }

        [Test]
        public void ControlFrameQueue_PingFloodWhileDataWriteHeld_FailsConnectionWithEnhanceYourCalm()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                var requestB = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/b"));
                var taskB = conn.SendRequestAsync(requestB, new RequestContext(requestB), cts.Token).AsTask();
                await serverCodec.ReadFrameAsync(16384, cts.Token);

                var dataHeld = gate.BlockWrite(count => count == FrameHeaderBytes + ControlQueueBodyLength, holdUntilReleased: true);
                var requestA = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/a"))
                    .WithBody(new byte[ControlQueueBodyLength]);
                var taskA = conn.SendRequestAsync(requestA, new RequestContext(requestA), cts.Token).AsTask();
                await serverCodec.ReadFrameAsync(16384, cts.Token);
                await WithWatchdog(dataHeld, cts.Token);

                // Nothing can be written while the DATA write is held: one PING past the bound fails
                // the connection (RFC 9113 Section 10.5) without waiting for the writer.
                var pingPayload = new byte[8];
                for (int i = 0; i <= Http2Connection.MaxQueuedControlFrames; i++)
                    await serverCodec.WriteFrameAsync(BuildControlQueuePing(pingPayload), cts.Token);

                var failure = await AssertTaskFailsWithin(taskB, cts.Token);
                var protocolError = failure.HttpError.InnerException as Http2ProtocolException;
                Assert.IsNotNull(protocolError, "connection failure carries the protocol error: " + failure);
                Assert.AreEqual(Http2ErrorCode.EnhanceYourCalm, protocolError.ErrorCode);
                Assert.IsFalse(conn.IsAlive);
                Assert.IsFalse(taskA.IsCompleted, "the connection failed while A's DATA write was still held");

                gate.Release();
                try
                {
                    await WithWatchdog(taskA, cts.Token);
                }
                catch (UHttpException)
                {
                    // A fails with the connection; only B's error is asserted.
                }

                conn.Dispose();
            });
        }

        private static async Task<UHttpException> AssertTaskFailsWithin(Task task, CancellationToken watchdog)
        {
            try
            {
                await WithWatchdog(task, watchdog);
            }
            catch (UHttpException ex)
            {
                return ex;
            }

            Assert.Fail("expected the request to fail with UHttpException");
            return null;
        }

        private static Http2Frame BuildControlQueuePing(byte[] payload) => new Http2Frame
        {
            Type = Http2FrameType.Ping,
            Flags = Http2FrameFlags.None,
            StreamId = 0,
            Payload = payload,
            Length = 8
        };
    }
}
