using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1227: <see cref="StreamingOptions.StreamingResponseIdleTimeoutMs"/> on an HTTP/2 streamed body. A
    /// read that waits longer than the timeout for the next DATA frame fails with a Timeout and the stream
    /// is reset with CANCEL; a buffered response on the same connection is not affected.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void StreamingIdleTimeout_StalledRead_FaultsWithTimeoutAndResetsStream()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { StreamingResponseIdleTimeoutMs = 200 });
                var serverCodec = new Http2FrameCodec(serverStream);

                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/idle"));
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await serverCodec.ReadFrameAsync(16384, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                using var response = await responseTask;

                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "hello", endStream: false), cts.Token);
                var buffer = new byte[16];
                int read = await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                Assert.AreEqual(5, read);

                // No further DATA: the next read waits on an empty queue until the idle timer fires.
                var error = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token));
                Assert.AreEqual(UHttpErrorType.Timeout, error.HttpError.Type);
                StringAssert.Contains("StreamingResponseIdleTimeoutMs", error.Message);
                Assert.IsFalse(cts.IsCancellationRequested, "the idle timer, not the caller's token, ended the read");

                var rst = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.RstStream && f.StreamId == streamId, cts.Token);
                Assert.AreEqual((uint)Http2ErrorCode.Cancel, ReadErrorCode(rst));

                // The body keeps reporting the timeout until the caller disposes it.
                var again = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await response.Body.ReadAsync(buffer, 0, buffer.Length, cts.Token));
                Assert.AreEqual(UHttpErrorType.Timeout, again.HttpError.Type);

                conn.Dispose();
            });
        }

        [Test]
        public void StreamingIdleTimeout_DefaultOff_ConnectionReportsZero()
        {
            var conn = new Http2Connection(System.IO.Stream.Null, "idle.local", 443, new Http2Options(), new StreamingOptions());
            try
            {
                Assert.AreEqual(0, conn.StreamingResponseIdleTimeoutMs);
            }
            finally
            {
                conn.Dispose();
            }
        }

        [Test]
        public void StreamingIdleTimeout_BufferedResponse_IsNotAffected()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(15000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token,
                    streamingOptions: new StreamingOptions { StreamingResponseIdleTimeoutMs = 1 });
                var serverCodec = new Http2FrameCodec(serverStream);

                // A buffered body source never arms the idle timer, so a 1 ms timeout cannot fail it.
                var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.example.com/buffered"));
                var responseTask = conn.SendRequestAsync(request, new RequestContext(request), cts.Token).AsTask();
                int streamId = (await serverCodec.ReadFrameAsync(16384, cts.Token)).StreamId;
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(streamId, 200), cts.Token);
                await PoolLeakPingBarrierAsync(serverCodec, cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(streamId, "done", endStream: true), cts.Token);

                using var response = await responseTask;
                Assert.AreEqual("done", System.Text.Encoding.ASCII.GetString(response.Body.ToArray()));
                conn.Dispose();
            });
        }
    }
}
