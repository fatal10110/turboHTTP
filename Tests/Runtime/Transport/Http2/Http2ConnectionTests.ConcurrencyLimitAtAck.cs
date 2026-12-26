using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1948: a raised SETTINGS_MAX_CONCURRENT_STREAMS admits requests at its ACK, like the other raised settings
    /// (#704). A server that enforces its own settings from the ACK on (RFC 9113 Section 6.5.3), as nghttp2 does,
    /// ends the connection for a stream above the old limit that arrives before it.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void SettingsMaxConcurrentStreamsIncrease_QueuedRequest_OpensItsStreamAfterTheAck()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var request = await QueueRequestAtLimitZeroAsync(conn, serverCodec, cts.Token);

                await ApplyLimitsBeforeTheirAcksAsync(conn, serverCodec, gate, cts.Token, 1);
                Assert.AreEqual(1, conn.QueuedAdmissionCount, "admitted before the SETTINGS ACK");
                Assert.IsFalse(conn.HasFreeStreamSlot);

                GetWriteLock(conn).Release();
                await serverCodec.WriteFrameAsync(BuildLimitTestPing(), cts.Token); // its ACK follows the queued one
                bool acked = false;
                Http2Frame frame;
                while ((frame = await serverCodec.ReadFrameAsync(16384, cts.Token)).Type != Http2FrameType.Headers)
                    acked |= frame.Type == Http2FrameType.Settings && frame.HasFlag(Http2FrameFlags.Ack);

                Assert.IsTrue(acked, "HEADERS before the SETTINGS ACK");
                await EndCountedStreamAsync(serverCodec, frame.StreamId, request, cts.Token);
            });
        }

        /// <summary>The first ACK must not use a limit that a later SETTINGS frame lowered again.</summary>
        [Test]
        public void SettingsMaxConcurrentStreamsIncrease_LoweredBeforeTheAck_AdmitsNoRequest()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                var request = await QueueRequestAtLimitZeroAsync(conn, serverCodec, cts.Token);

                await ApplyLimitsBeforeTheirAcksAsync(conn, serverCodec, gate, cts.Token, 1, 0);
                GetWriteLock(conn).Release();
                await Http2TestSync.ReadLoopBarrierAsync(serverCodec, cts.Token); // both ACKs are written
                Assert.AreEqual(1, conn.QueuedAdmissionCount, "admitted under a limit of 0");
                Assert.IsFalse(request.IsCompleted, "the request waits for a slot");

                await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 1, cts.Token);
                var headers = await ReadHeadersFrameAsync(serverCodec, cts.Token);
                await EndCountedStreamAsync(serverCodec, headers.StreamId, request, cts.Token);
            });
        }

        private static async Task<Task<UHttpResponse>> QueueRequestAtLimitZeroAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, CancellationToken ct)
        {
            await SendMaxConcurrentStreamsAndAwaitAckAsync(serverCodec, 0, ct);
            var request = SendForOrderTestAsync(conn, HttpMethod.GET, "/queued", ct);
            await WaitForConditionAsync(() => conn.QueuedAdmissionCount == 1, ct);
            return request;
        }

        /// <summary>
        /// Takes the write lock, so no ACK can be written, and returns once the client applied one SETTINGS frame
        /// per limit. The caller releases the lock.
        /// </summary>
        private static async Task ApplyLimitsBeforeTheirAcksAsync(
            Http2Connection conn, Http2FrameCodec serverCodec, GatedWriteStream gate, CancellationToken ct,
            params uint[] limits)
        {
            await GetWriteLock(conn).WaitAsync(ct);
            // Read before: the server's SETTINGS, its ACK, and the SETTINGS frame with the limit 0.
            const int settingsFrameBytes = FrameHeaderBytes + SettingBytes;
            var applied = gate.WaitForReadStartedAfter(
                2 * FrameHeaderBytes + settingsFrameBytes + limits.Length * settingsFrameBytes);
            foreach (uint limit in limits)
            {
                await serverCodec.WriteFrameAsync(
                    BuildSettingsFrame(BuildSettingsPayload(Http2SettingId.MaxConcurrentStreams, limit)), ct);
            }

            await WithWatchdog(applied, ct);
        }

        private static Http2Frame BuildLimitTestPing() => new Http2Frame
        {
            Type = Http2FrameType.Ping,
            Flags = Http2FrameFlags.None,
            StreamId = 0,
            Payload = new byte[8],
            Length = 8
        };
    }
}
