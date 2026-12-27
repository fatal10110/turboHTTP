using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Adversarial;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #406: the default receive windows as a peer sees them. The client advertises 1 MiB per stream and raises
    /// the connection window right after SETTINGS, so a 1 MiB response needs no WINDOW_UPDATE while it arrives.
    /// Unread responses use up the connection's buffer budget (StreamingOptions.MaxConnectionBufferedBytes)
    /// sooner with that window: they may hold back another response, but not for good.
    /// </summary>
    [TestFixture]
    public sealed class Http2ReceiveWindowDefaultTests
    {
        private const int OneMiB = 1024 * 1024;
        private const int ProtocolWindow = Http2Constants.DefaultInitialWindowSize;

        // The default MaxConnectionBufferedBytes is 8 MiB. Eight unread responses of 1 MiB fill it; seventeen of
        // 512 KiB exceed it, and still fit the last credit the connection granted.
        private const int UnreadWithinBudget = 8;
        private const int UnreadOverBudget = 17;
        private const int OverBudgetBytes = 512 * 1024;

        [Test]
        public void Handshake_AdvertisesOneMiB_AndRaisesTheConnectionWindowBeforeTheServerAnswers() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(10000);
            using var scope = Connect(new StreamingOptions());
            await scope.Connection.InitializeAsync(cts.Token);
            var codec = await ReadPrefaceAsync(scope.ServerStream, cts.Token);

            var settings = await codec.ReadFrameAsync(16384, cts.Token);
            Assert.AreEqual(Http2FrameType.Settings, settings.Type, "RFC 9113 Section 3.4: SETTINGS comes first");
            Assert.AreEqual(OneMiB, InitialWindowSizeOf(settings));

            var raise = await codec.ReadFrameAsync(16384, cts.Token);
            Assert.AreEqual(Http2FrameType.WindowUpdate, raise.Type);
            Assert.AreEqual(0, raise.StreamId, "the connection window (RFC 9113 Section 6.9.2: SETTINGS does not change it)");
            Assert.AreEqual(OneMiB - ProtocolWindow, ReadInt32(raise.Payload, 0));
        });

        [Test]
        public void Handshake_ConnectionBufferBelowTheProtocolWindow_SendsNoWindowUpdate() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(10000);
            using var scope = Connect(new StreamingOptions { MaxConnectionBufferedBytes = 1000 });
            await scope.Connection.InitializeAsync(cts.Token);
            var codec = await ReadPrefaceAsync(scope.ServerStream, cts.Token);
            Assert.AreEqual(Http2FrameType.Settings, (await codec.ReadFrameAsync(16384, cts.Token)).Type);

            await codec.WriteFrameAsync(Http2FrameType.Settings, Http2FrameFlags.None, 0, Array.Empty<byte>(), cts.Token);
            var next = await codec.ReadFrameAsync(16384, cts.Token);
            Assert.AreEqual(Http2FrameType.Settings, next.Type, "nothing is sent before the ACK of the server's SETTINGS");
            Assert.IsTrue(next.HasFlag(Http2FrameFlags.Ack));
        });

        /// <summary>
        /// The frame trace of one download: the server sends the whole 1 MiB on the credit of the handshake, without
        /// reading one more WINDOW_UPDATE. A sender behind a long round trip would wait for each of them.
        /// </summary>
        [Test]
        public void Download_OneMiB_ArrivesOnTheHandshakeCredit() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(20000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var download = await OpenAsync(server, "/download", cts.Token);
            await using var response = download.Response;

            Assert.AreEqual(OneMiB, server.ConnectionSendWindow, "connection credit before the first DATA");
            Assert.AreEqual(OneMiB, server.StreamSendWindow(download.StreamId), "stream credit before the first DATA");
            await SendWithinCreditAsync(server, download.StreamId, OneMiB, endStream: true, cts.Token);

            Assert.AreEqual(OneMiB, await ReadToEndAsync(response, cts.Token));
        });

        [TestCase(false)]
        [TestCase(true)]
        public void UnreadResponses_WithinTheConnectionBuffer_DoNotHoldBackAnotherResponse(bool ended) => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);
            var unread = await FillUnreadAsync(server, UnreadWithinBudget, OneMiB, ended, cts.Token);

            await AssertDownloadCompletesAsync(server, other, cts.Token);
            await DisposeAllAsync(unread);
        });

        /// <summary>
        /// Past the budget the connection grants no credit, so another response waits. The stall timeout
        /// (StreamingOptions.Http2StallTimeoutSeconds) ends unread responses and the waiting one continues.
        /// </summary>
        [Test]
        public void UnreadResponses_OverTheConnectionBuffer_HoldBackAnotherOnlyUntilTheStallTimeout() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);
            var unread = await FillUnreadAsync(server, UnreadOverBudget, OverBudgetBytes, endStream: false, cts.Token);
            await AssertHeldBackAsync(server, other, cts.Token);

            server.Client.ScanForStalledStreams(PastTheStallTimeout(server.Client));

            await AssertDownloadCompletesAsync(server, other, cts.Token);
            foreach (var response in unread)
                await AssertStalledAsync(response, cts.Token);
            await DisposeAllAsync(unread);
        });

        /// <summary>
        /// The same when the server had already ended the unread responses, which the scan for open streams does not
        /// see. Only as many are dropped as it takes, the oldest first.
        /// </summary>
        [Test]
        public void UnreadEndedResponses_OverTheConnectionBuffer_HoldBackAnotherOnlyUntilTheStallTimeout() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);
            var unread = await FillUnreadAsync(server, UnreadOverBudget, OverBudgetBytes, endStream: true, cts.Token);
            await AssertHeldBackAsync(server, other, cts.Token);

            server.Client.ScanForStalledStreams(Http2MonotonicClock.GetTimestamp());
            await server.SyncAsync(2, cts.Token);
            Assert.AreEqual(0, server.ConnectionSendWindow, "nothing is dropped before the stall timeout");

            server.Client.ScanForStalledStreams(PastTheStallTimeout(server.Client));

            await AssertDownloadCompletesAsync(server, other, cts.Token);
            await AssertStalledAsync(unread[0], cts.Token);
            for (int i = 1; i < unread.Count; i++)
                Assert.AreEqual(OverBudgetBytes, await ReadToEndAsync(unread[i], cts.Token), "response " + i);
            await DisposeAllAsync(unread);
        });

        /// <summary>
        /// The same when the server reset the unread responses: what arrived before the reset stays readable, so it
        /// stays buffered. The reader of a dropped one still learns of the reset, not of the stall.
        /// </summary>
        [Test]
        public void UnreadResetResponses_OverTheConnectionBuffer_HoldBackAnotherOnlyUntilTheStallTimeout() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);
            var unread = await FillUnreadAsync(server, UnreadOverBudget, OverBudgetBytes, endStream: false, cts.Token);
            await AssertHeldBackAsync(server, other, cts.Token);
            for (int i = 0; i < unread.Count; i++)
                await server.WriteResetAsync(other.StreamId + 2 * (i + 1), Http2ErrorCode.InternalError, cts.Token);
            await server.SyncAsync(2, cts.Token);
            Assert.AreEqual(1, server.Client.OpenStreamCount, "only the other response is still open");

            server.Client.ScanForStalledStreams(Http2MonotonicClock.GetTimestamp());
            await server.SyncAsync(3, cts.Token);
            Assert.AreEqual(0, server.ConnectionSendWindow, "nothing is dropped before the stall timeout");

            server.Client.ScanForStalledStreams(PastTheStallTimeout(server.Client));

            await AssertDownloadCompletesAsync(server, other, cts.Token);
            await AssertResetAsync(unread[0], cts.Token);
            for (int i = 1; i < unread.Count; i++)
            {
                await ReadExactlyAsync(unread[i], OverBudgetBytes, cts.Token);
                await AssertResetAsync(unread[i], cts.Token);
            }
            await DisposeAllAsync(unread);
        });

        [Test]
        public void UnreadEndedResponses_OverTheConnectionBuffer_DisposingOneLetsAnotherContinue() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);
            var unread = await FillUnreadAsync(server, UnreadOverBudget, OverBudgetBytes, endStream: true, cts.Token);
            await AssertHeldBackAsync(server, other, cts.Token);

            await unread[0].DisposeAsync();

            await AssertDownloadCompletesAsync(server, other, cts.Token);
            await DisposeAllAsync(unread);
        });

        /// <summary>A received response is kept however long it stays unread while it holds nobody back.</summary>
        [Test]
        public void UnreadEndedResponses_WithinTheConnectionBuffer_SurviveTheStallTimeout() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);
            var unread = await FillUnreadAsync(server, UnreadWithinBudget, OneMiB, endStream: true, cts.Token);
            await server.SyncAsync(1, cts.Token);

            server.Client.ScanForStalledStreams(PastTheStallTimeout(server.Client));

            foreach (var response in unread)
                Assert.AreEqual(OneMiB, await ReadToEndAsync(response, cts.Token));
            await AssertDownloadCompletesAsync(server, other, cts.Token);
            await DisposeAllAsync(unread);
        });

#if NETCOREAPP // Unity's conservative collector gives no such guarantee.
        /// <summary>The connection's record of an ended body must not keep a response the caller dropped alive (#583).</summary>
        [Test]
        public void UnreadEndedResponse_Dropped_IsCollectedAndReturnsItsBudget() => AssertAsync.Run(async () =>
        {
            using var cts = new CancellationTokenSource(30000);
            using var server = await ScriptedHttp2Server.StartAsync(cts.Token);
            await FillUnreadAsync(server, UnreadOverBudget, OverBudgetBytes, endStream: true, cts.Token);
            var other = await OpenAsync(server, "/other", cts.Token);

            while (server.Client.ConnectionBufferedBytes > 0)
            {
                cts.Token.ThrowIfCancellationRequested();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Yield();
            }

            await AssertDownloadCompletesAsync(server, other, cts.Token);
        });
#endif

        // ---- helpers ----

        private static long PastTheStallTimeout(Http2Connection connection) =>
            Http2MonotonicClock.GetTimestamp() +
            Http2MonotonicClock.ToTimestampTicks(TimeSpan.FromMilliseconds(connection.StallTimeoutMilliseconds + 1000));

        /// <summary>Uses up the connection credit on a response that is read at once, and checks that no more comes.</summary>
        private static async Task AssertHeldBackAsync(
            ScriptedHttp2Server server, (UHttpStreamingResponse Response, int StreamId) other, CancellationToken ct)
        {
            await server.SyncAsync(1, ct);
            int left = (int)server.ConnectionSendWindow;
            Assert.That(left, Is.InRange(1, OneMiB / 2 - 1), "credit left, below the half where it is renewed");
            await SendWithinCreditAsync(server, other.StreamId, left, endStream: false, ct);
            await ReadExactlyAsync(other.Response, left, ct);
            await server.SyncAsync(1, ct);
            Assert.AreEqual(0, server.ConnectionSendWindow, "no credit while the unread responses exceed the budget");
        }

        /// <summary>Three windows, so the rest of the body needs new stream and connection credit on its way.</summary>
        private static async Task AssertDownloadCompletesAsync(
            ScriptedHttp2Server server, (UHttpStreamingResponse Response, int StreamId) download, CancellationToken ct)
        {
            const int size = 3 * OneMiB;
            await using var response = download.Response;
            var reading = Task.Run(() => ReadToEndAsync(response, ct), ct);
            await server.WriteDataAsync(download.StreamId, new byte[size], endStream: true, ct);
            Assert.AreEqual(size, await reading);
        }

        private static async Task AssertStalledAsync(UHttpStreamingResponse response, CancellationToken ct)
        {
            var error = await ScenarioAssert.ThrowsAsync<UHttpException>(ReadToEndAsync(response, ct), "a dropped body");
            Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type, "the reader learns why its body was dropped");
        }

        /// <summary>The next read reports the reset at once: no data is left before it.</summary>
        private static async Task AssertResetAsync(UHttpStreamingResponse response, CancellationToken ct)
        {
            var error = await ScenarioAssert.ThrowsAsync<UHttpException>(
                ReadExactlyAsync(response, 1, ct), "a body the server reset");
            Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type);
            StringAssert.Contains("RST_STREAM", error.HttpError.Message);
        }

        private static async Task<List<UHttpStreamingResponse>> FillUnreadAsync(
            ScriptedHttp2Server server, int count, int bytes, bool endStream, CancellationToken ct)
        {
            var responses = new List<UHttpStreamingResponse>();
            for (int i = 0; i < count; i++)
            {
                var (response, streamId) = await OpenAsync(server, "/unread/" + i, ct);
                responses.Add(response);
                await server.WriteDataAsync(streamId, new byte[bytes], endStream, ct);
            }

            return responses;
        }

        private static async Task<(UHttpStreamingResponse Response, int StreamId)> OpenAsync(
            ScriptedHttp2Server server, string path, CancellationToken ct)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://" + ScriptedHttp2Server.Authority + path));
            var responding = server.Client.SendStreamingRequestAsync(request, new RequestContext(request), ct).AsTask();
            int streamId = await server.NextRequestAsync(ct);
            await server.WriteHeadersAsync(streamId, new HpackBlock().Status(200).ToArray(), endStream: false, ct);
            return (await responding, streamId);
        }

        /// <summary>Writes DATA without reading a client frame; fails when the credit already granted is too small.</summary>
        private static async Task SendWithinCreditAsync(
            ScriptedHttp2Server server, int streamId, int bytes, bool endStream, CancellationToken ct)
        {
            Assert.LessOrEqual(bytes, Math.Min(server.ConnectionSendWindow, server.StreamSendWindow(streamId)), "credit");
            await server.WriteDataAsync(streamId, new byte[bytes], endStream, ct);
        }

        private static async Task<long> ReadToEndAsync(UHttpStreamingResponse response, CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await response.Body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                total += read;
            return total;
        }

        private static async Task ReadExactlyAsync(UHttpStreamingResponse response, int bytes, CancellationToken ct)
        {
            var buffer = new byte[bytes];
            for (int total = 0; total < bytes;)
            {
                int read = await response.Body.ReadAsync(buffer, total, bytes - total, ct);
                Assert.Greater(read, 0, "the body ended early");
                total += read;
            }
        }

        private static async Task DisposeAllAsync(List<UHttpStreamingResponse> responses)
        {
            foreach (var response in responses)
                await response.DisposeAsync();
        }

        private static Http2ConnectionScope Connect(StreamingOptions streamingOptions)
        {
            var duplex = new TestDuplexStream();
            return new Http2ConnectionScope(
                new Http2Connection(duplex.ClientStream, new Http2Options(), streamingOptions), duplex);
        }

        private static async Task<Http2FrameCodec> ReadPrefaceAsync(Stream serverStream, CancellationToken ct)
        {
            var preface = new byte[Http2Constants.ConnectionPreface.Length];
            for (int read = 0; read < preface.Length;)
            {
                int n = await serverStream.ReadAsync(preface, read, preface.Length - read, ct);
                if (n == 0)
                    throw new IOException("closed before the preface");
                read += n;
            }

            return new Http2FrameCodec(serverStream);
        }

        private static int InitialWindowSizeOf(Http2Frame settings)
        {
            for (int i = 0; i + 6 <= settings.Length; i += 6)
            {
                if (((settings.Payload[i] << 8) | settings.Payload[i + 1]) == (int)Http2SettingId.InitialWindowSize)
                    return ReadInt32(settings.Payload, i + 2);
            }

            return ProtocolWindow;
        }

        private static int ReadInt32(byte[] bytes, int offset) =>
            (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
    }
}
