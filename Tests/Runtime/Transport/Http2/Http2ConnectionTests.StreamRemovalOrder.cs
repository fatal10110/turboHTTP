using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1913: who removes a stream that both END_STREAM flags close (RFC 9113 Section 5.1). The side that closes
    /// second removes it. The request side counts as closed when the write that carried END_STREAM returned, so the
    /// response can be complete, and read to its end, while the stream is still in the table.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        [Test]
        public void StreamRemoval_ResponseReadWhileEndStreamWriteReturns_UploaderRemovesTheStream()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);

                // Only the DATA frame is this long. The peer gets it; the uploader stays inside the write.
                const int uploadBytes = 4096;
                var held = gate.HoldAfterWrite(count => count >= uploadBytes);
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"))
                    .WithBody(new byte[uploadBytes]);
                var responseTask = conn.SendStreamingRequestAsync(request, new RequestContext(request), cts.Token)
                    .AsTask();
                var headers = await PoolLeakReadHeadersAsync(serverCodec, cts.Token);
                Assert.AreEqual(uploadBytes, await ReadUploadGrantingWindowAsync(serverCodec, headers.StreamId, cts.Token));
                await WithWatchdog(held, cts.Token, "the END_STREAM write to be held");

                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200), cts.Token);
                await serverCodec.WriteFrameAsync(BuildDataFrame(headers.StreamId, "done", endStream: true), cts.Token);
                await using var response = await WithWatchdogResult(responseTask, cts.Token, "the response");
                Assert.AreEqual("done", await ReadAllTextAsync(response, cts.Token));

                var stream = PoolLeakCaptureStreams(conn, 1)[0];
                Assert.IsTrue(stream.IsRemoteClosed, "the peer's END_STREAM was handled");
                Assert.IsFalse(stream.IsLocalClosed, "the uploader has not returned from its last write");

                gate.Release();
                await AssertStreamsRemovedAsync(conn, "the uploader closed the request side");
                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }
    }
}
