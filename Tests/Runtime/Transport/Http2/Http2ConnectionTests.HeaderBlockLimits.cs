using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1754: a header or trailer block over the hard limit ends the connection (RFC 9113 Section 10.5.1). The
    /// request it answers fails with the non-retryable LimitExceeded of the stream-scoped limits (#1729); the
    /// other streams keep the retryable NetworkError.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        public enum HeaderBlockCap
        {
            EncodedBytes,
            ContinuationCount,
            DecodedBytes,
            DecodedBytesSplitBlock
        }

        // Decoded limit 1024 bytes; encoded limit 16384 (never below one full frame).
        private static Http2Options SmallHardLimitOptions(bool enablePush = false) => new Http2Options
        {
            MaxHeaderListSize = 1024,
            MaxDecodedHeaderBytes = 1024,
            EnablePush = enablePush
        };

        [Test]
        public void HeaderBlockOverHardLimit_FailsItsRequestAsLimitExceeded_OthersAsNetworkError(
            [Values] HeaderBlockCap cap, [Values(false, true)] bool trailers)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, SmallHardLimitOptions());
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                // The other streams are on both sides of the refused one.
                var (before, _) = await StartLimitRequestAsync(conn, serverCodec, "/before", cts.Token);
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/refused"));
                var refused = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int refusedId = (await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;
                var (after, _) = await StartLimitRequestAsync(conn, serverCodec, "/after", cts.Token);

                UHttpException error;
                if (trailers)
                {
                    await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, refusedId, Array.Empty<byte>(),
                        serverEncoder.Encode(new List<(string, string)> { (":status", "200") }).ToArray(),
                        endStream: false, split: false, cts.Token);
                    await using var response = await WithWatchdogResult(refused, cts.Token);
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                    await WriteOverHardLimitBlockAsync(serverCodec, serverEncoder, refusedId, cap, cts.Token);
                    error = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                        async () => await response.Body.ReadAsync(new byte[16], cts.Token));
                    var trailerError = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                        async () => await response.GetTrailersAsync(cts.Token));
                    AssertNotRetryableLimit(trailerError, ExpectedCapText(cap));
                }
                else
                {
                    await WriteOverHardLimitBlockAsync(serverCodec, serverEncoder, refusedId, cap, cts.Token);
                    error = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                        async () => await WithWatchdogResult(refused, cts.Token));
                }

                AssertNotRetryableLimit(error, ExpectedCapText(cap));
                await AssertRetryableConnectionFailureAsync(before, cts.Token);
                await AssertRetryableConnectionFailureAsync(after, cts.Token);

                var expectedCode = cap == HeaderBlockCap.EncodedBytes || cap == HeaderBlockCap.ContinuationCount
                    ? Http2ErrorCode.EnhanceYourCalm
                    : Http2ErrorCode.CompressionError;
                await AssertGoAwayAsync(serverCodec, expectedCode);
                Assert.IsFalse(conn.IsAlive);
            });
        }

        [Test]
        public void MalformedHpackBlock_FailsEveryRequestAsNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, SmallHardLimitOptions());
                var serverCodec = new Http2FrameCodec(serverStream);

                var (offending, offendingId) = await StartLimitRequestAsync(conn, serverCodec, "/offending", cts.Token);
                var (other, _) = await StartLimitRequestAsync(conn, serverCodec, "/other", cts.Token);

                // Index 0 is never valid (RFC 7541 Section 6.1).
                await WriteFieldBlockAsync(serverCodec, Http2FrameType.Headers, offendingId, Array.Empty<byte>(),
                    new byte[] { 0x80 }, endStream: true, split: false, cts.Token);

                await AssertRetryableConnectionFailureAsync(offending, cts.Token);
                await AssertRetryableConnectionFailureAsync(other, cts.Token);
                await AssertGoAwayAsync(serverCodec, Http2ErrorCode.CompressionError);
            });
        }

        // The frames carry the id of the request the push is associated with, but the block is the promised
        // request (RFC 9113 Section 8.4), not that request's response.
        [Test]
        public void PushPromiseBlockOverHardLimit_FailsTheAssociatedRequestAsNetworkError([Values] HeaderBlockCap cap)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, SmallHardLimitOptions(enablePush: true));
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var (associated, associatedId) = await StartLimitRequestAsync(conn, serverCodec, "/page", cts.Token);
                await WriteOverHardLimitBlockAsync(
                    serverCodec, serverEncoder, associatedId, cap, cts.Token, promisedStreamId: 2);

                await AssertRetryableConnectionFailureAsync(associated, cts.Token);
            });
        }

        [Test]
        public void HeaderBlockOverHardLimit_GoAwayWriteFails_IsStillLimitExceeded()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                GatedWriteStream clientStream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, SmallHardLimitOptions(), wrapClientStream: s => clientStream = new GatedWriteStream(s));
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                var (refused, refusedId) = await StartLimitRequestAsync(conn, serverCodec, "/refused", cts.Token);
                var (other, _) = await StartLimitRequestAsync(conn, serverCodec, "/other", cts.Token);

                // The failed GOAWAY write fails the connection before the read loop does.
                _ = clientStream.BlockWrite(_ => throw new IOException("connection reset by the test"));
                await WriteOverHardLimitBlockAsync(
                    serverCodec, serverEncoder, refusedId, HeaderBlockCap.DecodedBytes, cts.Token);

                var error = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(refused, cts.Token));
                AssertNotRetryableLimit(error, ExpectedCapText(HeaderBlockCap.DecodedBytes));
                var otherError = await AssertRetryableConnectionFailureAsync(other, cts.Token);
                StringAssert.Contains("write failed", otherError.HttpError.Message);
            });
        }

        [Test]
        public void HeaderBlockOverHardLimit_UploadSeesTheClosedConnectionFirst_IsStillLimitExceeded()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token, SmallHardLimitOptions());
                var serverCodec = new Http2FrameCodec(serverStream);
                using var serverEncoder = new HpackEncoder();

                // RFC 9113 Section 6.9.2: a zero initial window blocks the upload after HEADERS.
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                    .WithBody(new byte[4096]);
                var refused = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int refusedId = (await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token)).StreamId;

                // Runs inside FailAllStreams, between the connection token's cancellation and the failing of the
                // streams: the blocked upload is woken there and the dispatch ends before the read loop goes on.
                using var dispatchEnded = new ManualResetEventSlim();
                _ = refused.ContinueWith(_ => dispatchEnded.Set(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                var endedInTheGap = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = GetConnectionToken(conn).Register(() =>
                {
                    conn.WakeSendWindowWaiters();
                    endedInTheGap.TrySetResult(dispatchEnded.Wait(TimeSpan.FromSeconds(10)));
                });

                await WriteOverHardLimitBlockAsync(
                    serverCodec, serverEncoder, refusedId, HeaderBlockCap.DecodedBytes, cts.Token);

                var error = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                    async () => await WithWatchdogResult(refused, cts.Token));
                AssertNotRetryableLimit(error, ExpectedCapText(HeaderBlockCap.DecodedBytes));
                Assert.IsTrue(await WithWatchdogResult(endedInTheGap.Task, cts.Token),
                    "the dispatch must end before its stream is failed");
            });
        }

        private static CancellationToken GetConnectionToken(Http2Connection conn)
        {
            var field = typeof(Http2Connection).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return ((CancellationTokenSource)field.GetValue(conn)).Token;
        }

        private static string ExpectedCapText(HeaderBlockCap cap)
        {
            switch (cap)
            {
                case HeaderBlockCap.EncodedBytes: return "exceeds limit 16384";
                case HeaderBlockCap.ContinuationCount: return "CONTINUATION frames";
                default: return "Decoded header block exceeds 1024 bytes";
            }
        }

        private static async Task WriteOverHardLimitBlockAsync(
            Http2FrameCodec codec, HpackEncoder encoder, int streamId, HeaderBlockCap cap, CancellationToken ct,
            int promisedStreamId = 0)
        {
            bool push = promisedStreamId != 0;
            var type = push ? Http2FrameType.PushPromise : Http2FrameType.Headers;
            var prefix = push ? new byte[] { 0, 0, 0, (byte)promisedStreamId } : Array.Empty<byte>();

            if (cap == HeaderBlockCap.DecodedBytes || cap == HeaderBlockCap.DecodedBytesSplitBlock)
            {
                await WriteFieldBlockAsync(codec, type, streamId, prefix, encoder.Encode(OverLimitFields()).ToArray(),
                    endStream: !push, split: cap == HeaderBlockCap.DecodedBytesSplitBlock, ct);
                return;
            }

            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = type,
                Flags = push ? Http2FrameFlags.None : Http2FrameFlags.EndStream,
                StreamId = streamId,
                Payload = prefix,
                Length = prefix.Length
            }, ct);

            if (cap == HeaderBlockCap.ContinuationCount)
            {
                for (int i = 0; i <= Http2Connection.MaxContinuationFramesPerHeaderBlock; i++)
                    await WriteContinuationAsync(codec, streamId, Array.Empty<byte>(), ct);
                return;
            }

            // 5 * 4096 bytes: the last frame goes over the 16384-byte limit.
            for (int i = 0; i < 5; i++)
                await WriteContinuationAsync(codec, streamId, new byte[4096], ct);
        }

        private static async Task<UHttpException> AssertRetryableConnectionFailureAsync(
            Task<UHttpResponse> request, CancellationToken ct)
        {
            var error = await TestHelpers.AssertThrowsInstanceOfAsync<UHttpException>(
                async () => await WithWatchdogResult(request, ct));
            Assert.AreEqual(UHttpErrorType.NetworkError, error.HttpError.Type, error.ToString());
            Assert.IsTrue(error.HttpError.IsRetryable());
            return error;
        }

        private static async Task AssertGoAwayAsync(Http2FrameCodec serverCodec, Http2ErrorCode expected)
        {
            var goaway = await ReadMatchingFrameAsync(serverCodec, f => f.Type == Http2FrameType.GoAway, 5000);
            Assert.AreEqual((uint)expected, ReadGoAwayErrorCode(goaway));
        }
    }
}
