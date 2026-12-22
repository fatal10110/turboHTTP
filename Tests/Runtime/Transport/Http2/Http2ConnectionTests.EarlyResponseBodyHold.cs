using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;
using TurboHTTP.Tests.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1686: the upload continues after a complete early response (RFC 9113 Section 8.1), so its bytes must
    /// still be the caller's after the request and the response were disposed.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        private const int HeldBodyLength = 200 * 1024;
        private const byte HeldBodyByte = 0x5A;

        /// <summary>The response arrives while the first DATA write is held.</summary>
        [Test]
        public void EarlyResponse_RequestAndResponseDisposedDuringUpload_ServerReceivesTheCallersBytes(
            [Values] bool clientCreated,
            [Values] bool rewritingInterceptor)
        {
            AssertAsync.Run(() => UploadSurvivesDisposeAsync(
                clientCreated, rewritingInterceptor, count => count > 1024));
        }

        /// <summary>
        /// The response arrives while the HEADERS write is held: the request is disposed before the upload
        /// starts to read the body.
        /// </summary>
        [Test]
        public void EarlyResponse_RequestAndResponseDisposedBeforeUploadStarts_ServerReceivesTheCallersBytes(
            [Values] bool clientCreated,
            [Values] bool rewritingInterceptor)
        {
            AssertAsync.Run(() => UploadSurvivesDisposeAsync(clientCreated, rewritingInterceptor, _ => true));
        }

        /// <summary>
        /// An interceptor gives the client-created request another leased body before it dispatches: the body that
        /// is uploaded is held, not only the one the send started with.
        /// </summary>
        [Test]
        public void EarlyResponse_RequestDisposed_BodySetByInterceptor_ServerReceivesItsBytes()
        {
            AssertAsync.Run(() => UploadSurvivesDisposeAsync(
                clientCreated: true,
                rewritingInterceptor: false,
                count => count > 1024,
                owner => new BodyReplacingInterceptor(owner)));
        }

        /// <summary>
        /// The caller disposes an incomplete response while the upload waits for window the server never grants:
        /// that ends the upload, so its body is released without another frame from the server.
        /// </summary>
        [Test]
        public void IncompleteResponseDisposed_UploadBlockedOnWindow_EndsDispatchAndReleasesBody()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);
                var transport = new ConnectionTransport(conn);
                using var client = new UHttpClient(
                    new UHttpClientOptions { Transport = transport, DisposeTransport = true });
                var owner = new OverwritingMemoryOwner(4096, HeldBodyByte);

                var send = client.Post("https://test.example.com/upload").WithLeasedBody(owner)
                    .SendStreamingAsync(cts.Token).AsTask();
                var headers = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Headers, cts.Token);
                await serverCodec.WriteFrameAsync(BuildResponseHeadersFrame(headers.StreamId, 200), cts.Token);
                var response = await WithWatchdogResult(send, cts.Token);
                await WaitForConditionAsync(
                    () => ReadConnectionField<TaskCompletionSource<bool>>(conn, "_sendWindowSignal") != null, cts.Token);

                response.Dispose();

                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.Cancel, cts.Token);
                await WithWatchdog(transport.Dispatch, cts.Token);
                await WithWatchdog(owner.Released, cts.Token);
                Assert.AreEqual(1, owner.DisposeCount);
                Assert.IsTrue(conn.IsAlive);
            });
        }

        /// <summary>
        /// The server resets the stream during a DATA write and the caller gets the error; then the connection
        /// closes, which fails the write. The dispatch must not offer the request for a replay: the caller was
        /// told that it failed (the PUT would otherwise be sent again on another connection).
        /// </summary>
        [Test]
        public void StreamErrorReported_ThenConnectionCloses_DispatchFailureIsNotReplayable()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                GatedWriteStream clientStream = null;
                var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                    cts.Token, wrapClientStream: inner => clientStream = new GatedWriteStream(inner));
                var serverCodec = new Http2FrameCodec(serverStream);
                var transport = new ConnectionTransport(conn);
                using var client = new UHttpClient(
                    new UHttpClientOptions { Transport = transport, DisposeTransport = true });
                var owner = new OverwritingMemoryOwner(4096, HeldBodyByte);

                var dataHeld = clientStream.BlockWrite(count => count > 1024);
                var send = client.Put("https://test.example.com/upload").WithLeasedBody(owner)
                    .SendBufferedAsync(cts.Token).AsTask();
                await WithWatchdog(dataHeld, cts.Token);
                int streamId = GetActiveStreams(conn).Keys.Single();
                await serverCodec.WriteFrameAsync(
                    BuildRstStreamFrame(streamId, Http2ErrorCode.InternalError), cts.Token);
                await TestHelpers.AssertThrowsAsync<UHttpException>(() => WithWatchdog(send, cts.Token));
                Assert.IsFalse(transport.Dispatch.IsCompleted, "the DATA write is still held");
                Assert.AreEqual(0, owner.DisposeCount, "the held write reads the body");

                conn.Dispose();

                // The exact type: Http2RetryableRequestException derives from it.
                await TestHelpers.AssertThrowsAsync<UHttpException>(
                    () => WithWatchdog(transport.Dispatch, cts.Token));
                await WithWatchdog(owner.Released, cts.Token);
                Assert.AreEqual(1, owner.DisposeCount);
            });
        }

        private async Task UploadSurvivesDisposeAsync(
            bool clientCreated,
            bool rewritingInterceptor,
            Func<int, bool> heldWrite,
            Func<OverwritingMemoryOwner, IHttpInterceptor> bodyReplacer = null)
        {
            using var cts = new CancellationTokenSource(10000);
            GatedWriteStream clientStream = null;
            var (conn, serverStream, _) = await CreateInitializedConnectionAsync(
                cts.Token, wrapClientStream: inner => clientStream = new GatedWriteStream(inner));
            var serverCodec = new Http2FrameCodec(serverStream);

            // Enough window for the whole body: a complete response with no window left ends the upload (#710).
            await serverCodec.WriteFrameAsync(BuildWindowUpdateFrame(0, HeldBodyLength), cts.Token);
            await WriteSettingsAndReadAckAsync(
                serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, HeldBodyLength), cts.Token);

            var options = new UHttpClientOptions
            {
                Transport = new ConnectionTransport(conn),
                DisposeTransport = true
            };
            if (rewritingInterceptor)
            {
                var defaults = new HttpHeaders();
                defaults.Set("X-Rewritten", "1");
                options.Interceptors.Add(new DefaultHeadersInterceptor(defaults));
            }

            var owner = new OverwritingMemoryOwner(HeldBodyLength, HeldBodyByte);
            var sentFirst = owner;
            if (bodyReplacer != null)
            {
                sentFirst = new OverwritingMemoryOwner(16, 0x11);
                options.Interceptors.Add(bodyReplacer(owner));
            }

            using var client = new UHttpClient(options);
            const string url = "https://test.example.com/upload";
            using var request = (clientCreated ? client.Post(url) : new UHttpRequest(HttpMethod.POST, new Uri(url)))
                .WithLeasedBody(sentFirst);

            var writeHeld = clientStream.BlockWrite(heldWrite);
            var send = clientCreated
                ? request.SendStreamingAsync(cts.Token).AsTask()
                : client.SendStreamingAsync(request, cts.Token);
            await WithWatchdog(writeHeld, cts.Token);
            int streamId = GetActiveStreams(conn).Keys.Single();
            await serverCodec.WriteFrameAsync(
                BuildResponseHeadersFrame(streamId, 200, endStream: true), cts.Token);

            using (var response = await WithWatchdogResult(send, cts.Token))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            request.Dispose();
            clientStream.Release();

            int received = 0;
            bool ended = false;
            while (!ended)
            {
                var frame = await ReadFrameMatchingAsync(
                    serverCodec, f => f.Type == Http2FrameType.Data || f.Type == Http2FrameType.RstStream, cts.Token);
                Assert.AreEqual(Http2FrameType.Data, frame.Type, "the upload must not be reset");
                Assert.IsTrue(
                    frame.Payload.Take(frame.Length).All(b => b == HeldBodyByte),
                    $"foreign bytes in the DATA frame at offset {received}");
                received += frame.Length;
                ended = frame.HasFlag(Http2FrameFlags.EndStream);
            }

            Assert.AreEqual(HeldBodyLength, received);
            await WithWatchdog(owner.Released, cts.Token);
            Assert.AreEqual(1, owner.DisposeCount);
            await WithWatchdog(sentFirst.Released, cts.Token);
            Assert.AreEqual(1, sentFirst.DisposeCount);
        }

        private sealed class BodyReplacingInterceptor : IHttpInterceptor
        {
            private readonly OverwritingMemoryOwner _owner;

            public BodyReplacingInterceptor(OverwritingMemoryOwner owner) => _owner = owner;

            public DispatchFunc Wrap(DispatchFunc next) =>
                (request, handler, context, ct) => next(request.WithLeasedBody(_owner), handler, context, ct);
        }

        private sealed class ConnectionTransport : IHttpTransport
        {
            private readonly Http2Connection _connection;

            public ConnectionTransport(Http2Connection connection) => _connection = connection;

            public Task Dispatch { get; private set; }

            public Task DispatchAsync(
                UHttpRequest request, IHttpHandler handler, RequestContext context, CancellationToken cancellationToken)
                => Dispatch = _connection.DispatchAsync(request, handler, context, cancellationToken);

            public void Dispose() => _connection.Dispose();
        }
    }
}
