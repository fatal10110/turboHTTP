using System;
using System.Collections.Generic;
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
    /// The open-stream counter that admission and drain read (#684) agrees with the stream table on every
    /// removal path, so a slot under SETTINGS_MAX_CONCURRENT_STREAMS (RFC 9113 Section 5.1.2) is neither given
    /// out twice nor lost.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void OpenStreamCount_LimitReached_NextRequestOpensOnlyWhenAStreamEnds()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 2, cts.Token);
                AssertOpenStreams(conn, 0);

                var (first, firstId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                AssertOpenStreams(conn, 1);
                Assert.IsTrue(conn.HasFreeStreamSlot);
                var (second, secondId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                AssertOpenStreams(conn, 2);
                Assert.IsFalse(conn.HasFreeStreamSlot);

                var third = SendForOrderTestAsync(conn, HttpMethod.GET, "/third", cts.Token);
                await WaitForConditionAsync(() => conn.QueuedAdmissionCount == 1, cts.Token);
                AssertOpenStreams(conn, 2);

                await EndCountedStreamAsync(serverCodec, firstId, first, cts.Token);
                int thirdId = (await ReadHeadersFrameAsync(serverCodec, cts.Token)).StreamId;
                AssertOpenStreams(conn, 2);
                Assert.IsFalse(conn.HasFreeStreamSlot, "the freed slot went to the waiter");

                await EndCountedStreamAsync(serverCodec, secondId, second, cts.Token);
                await EndCountedStreamAsync(serverCodec, thirdId, third, cts.Token);
                AssertOpenStreams(conn, 0);
                Assert.IsTrue(conn.HasFreeStreamSlot);
            });
        }

        [Test]
        public void OpenStreamCount_EveryStreamRemovalPath_FreesExactlyOneSlot()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 2, cts.Token);
                var (kept, keptId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);

                var endings = new (string Name, Func<int, CancellationTokenSource, Task> End)[]
                {
                    ("RST_STREAM", (id, _) =>
                        serverCodec.WriteFrameAsync(BuildRstStreamFrame(id, Http2ErrorCode.Cancel), cts.Token)),
                    ("cancellation", (_, request) =>
                    {
                        request.Cancel();
                        return Task.CompletedTask;
                    }),
                    ("stream error", (id, _) => serverCodec.WriteFrameAsync(BuildZeroWindowUpdate(id), cts.Token)),
                    ("malformed response", (id, _) => serverCodec.WriteFrameAsync(
                        BuildResponseHeadersFrame(
                            id, 200, new Dictionary<string, string> { { "content-length", "5" } }, endStream: true),
                        cts.Token)),
                };
                foreach (var (name, end) in endings)
                {
                    using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    var (request, id) = await OpenCountedStreamAsync(conn, serverCodec, requestCts.Token);
                    AssertOpenStreams(conn, 2, name);
                    Assert.IsFalse(conn.HasFreeStreamSlot, name);

                    await end(id, requestCts);
                    await TestHelpers.AssertThrowsInstanceOfAsync<Exception>(() => request);
                    // A frame for the closed stream, and the frames before it, are handled when the ACK is back.
                    await serverCodec.WriteFrameAsync(BuildRstStreamFrame(id, Http2ErrorCode.Cancel), cts.Token);
                    await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token);
                    AssertOpenStreams(conn, 1, name);
                    Assert.IsTrue(conn.HasFreeStreamSlot, name);
                }

                await EndCountedStreamAsync(serverCodec, keptId, kept, cts.Token);
                AssertOpenStreams(conn, 0);
            });
        }

        [Test]
        public void OpenStreamCount_ConnectionFailure_IsZero()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var requests = new List<Task>();
                for (int i = 0; i < 5; i++)
                    requests.Add((await OpenCountedStreamAsync(conn, serverCodec, cts.Token)).Request);
                AssertOpenStreams(conn, 5);

                // The peer closes the connection.
                serverStream.Dispose();
                foreach (var request in requests)
                    await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(() => request);
                AssertOpenStreams(conn, 0);
            });
        }

        [Test]
        public void OpenStreamCount_GoAway_CountsOnlyStreamsThePeerProcesses_ThenCloses()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var (processed, processedId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                var (refused, _) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);

                await serverCodec.WriteFrameAsync(
                    BuildGoAwayFrameForTest(processedId, Http2ErrorCode.NoError), cts.Token);
                var refusal = await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(() => refused);
                Assert.IsTrue(refusal.RequestNotProcessed);
                AssertOpenStreams(conn, 1);
                Assert.IsTrue(conn.IsAlive, "a stream is still open (RFC 9113 Section 6.8)");

                await EndCountedStreamAsync(serverCodec, processedId, processed, cts.Token);
                AssertOpenStreams(conn, 0);
                await AssertClosesWithoutHeadersAsync(serverCodec, cts.Token);
            });
        }

        [Test]
        public void OpenStreamCount_Http11Required_StreamLeavesTheCountOnce_ThenCloses()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var (other, otherId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);
                var (refused, refusedId) = await OpenCountedStreamAsync(conn, serverCodec, cts.Token);

                await serverCodec.WriteFrameAsync(
                    BuildRstStreamFrame(refusedId, Http2ErrorCode.Http11Required), cts.Token);
                await TestHelpers.AssertThrowsAsync<Http2RetryableRequestException>(() => refused);
                AssertOpenStreams(conn, 1);
                Assert.IsTrue(conn.IsAlive, "a stream is still open");

                await EndCountedStreamAsync(serverCodec, otherId, other, cts.Token);
                AssertOpenStreams(conn, 0);
                await AssertClosesWithoutHeadersAsync(serverCodec, cts.Token);
            });
        }

        [Test]
        public void OpenStreamCount_ConcurrentRemovalsOfOneStream_CountItOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(30000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                const int streams = 50;
                const int removers = 4;
                var requests = new List<Task>();
                for (int i = 0; i < streams; i++)
                    requests.Add((await OpenCountedStreamAsync(conn, serverCodec, cts.Token)).Request);

                var table = GetActiveStreams(conn).ToArray();
                AssertOpenStreams(conn, streams);
                int removed = 0;
                using (var start = new Barrier(removers))
                {
                    await Task.WhenAll(Enumerable.Range(0, removers).Select(_ => Task.Factory.StartNew(
                        () =>
                        {
                            foreach (var entry in table)
                            {
                                start.SignalAndWait(cts.Token);
                                if (conn.RemoveActiveStream(entry.Key, entry.Value))
                                    Interlocked.Increment(ref removed);
                            }
                        },
                        cts.Token,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default)));
                }

                Assert.AreEqual(streams, removed);
                AssertOpenStreams(conn, 0);

                // The requests lost their streams above: their own token ends them.
                cts.Cancel();
                foreach (var request in requests)
                    await TestHelpers.AssertThrowsInstanceOfAsync<Exception>(() => request);
                AssertOpenStreams(conn, 0);
            });
        }

        private static void AssertOpenStreams(Http2Connection conn, int expected, string path = null)
        {
            Assert.AreEqual(expected, GetActiveStreams(conn).Count, "streams in the table: " + path);
            Assert.AreEqual(expected, conn.OpenStreamCount, "the counter: " + path);
        }

        private static async Task<(Task<UHttpResponse> Request, int StreamId)> OpenCountedStreamAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, CancellationToken ct)
        {
            var request = SendForOrderTestAsync(conn, HttpMethod.GET, "/counted", ct);
            return (request, (await ReadHeadersFrameAsync(serverCodec, ct)).StreamId);
        }

        private async Task EndCountedStreamAsync(
            Http2FrameCodec serverCodec, int streamId, Task<UHttpResponse> request, CancellationToken ct)
        {
            await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200, endStream: true), ct);
            using (var response = await request)
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        // RFC 9113 Section 6.9: a stream error of type PROTOCOL_ERROR.
        private static Http2Frame BuildZeroWindowUpdate(int streamId) => new Http2Frame
        {
            Type = Http2FrameType.WindowUpdate,
            Flags = Http2FrameFlags.None,
            StreamId = streamId,
            Payload = new byte[4],
            Length = 4
        };
    }
}
