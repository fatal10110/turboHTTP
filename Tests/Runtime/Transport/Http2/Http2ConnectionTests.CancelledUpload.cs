using System;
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
    /// #1911: a request cancelled during its upload, after the response started (RFC 9113 Section 8.1), ends its
    /// dispatch as a cancellation wherever the uploader is at that moment. The cancellation aborts the upload, and
    /// an uploader that saw only the abort used to stop normally and wait for the handler, which nothing ends.
    /// </summary>
    public partial class Http2ConnectionTests
    {
        public enum UploaderPosition
        {
            /// <summary>Still inside the HEADERS write, before the cancellation callback is registered.</summary>
            HeadersWrite,

            /// <summary>Blocked on flow control (RFC 9113 Section 6.9.2).</summary>
            WindowWait,

            /// <summary>Inside the DATA write that a late WINDOW_UPDATE allowed; more of the body is left.</summary>
            DataWrite,

            /// <summary>Inside a read of the caller's body stream, which ignores its token.</summary>
            BodyRead
        }

        [Test]
        public void CancelledUpload_HandlerPending_DispatchEndsCancelledAndTheStreamIsReturned(
            [Values] UploaderPosition position, [Values] bool handlerFailsBeforeBodyDispose)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(10000);
                var (conn, serverStream, gate) = await CreateGatedConnectionAsync(cts.Token);
                var serverCodec = new Http2FrameCodec(serverStream);
                await WriteSettingsAndReadAckAsync(
                    serverCodec, BuildSettingsPayload(Http2SettingId.InitialWindowSize, 0), cts.Token);

                using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                var requestBody = new TokenIgnoringReadStream();
                var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.example.com/upload"));
                request = position == UploaderPosition.BodyRead
                    ? request.WithStreamBody(requestBody, contentLength: 4096)
                    : request.WithBody(new byte[4096]);

                Task held = null;
                if (position == UploaderPosition.HeadersWrite)
                    held = gate.HoldAfterWrite(count => count > LargestControlFrameBytes);

                var handler = new PendingResponseStartHandler();
                var dispatch = conn.DispatchAsync(request, handler, new RequestContext(request), requestCts.Token);
                var headers = await PoolLeakReadHeadersAsync(serverCodec, cts.Token);
                var stream = PoolLeakCaptureStreams(conn, 1)[0];

                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(headers.StreamId, 200, endStream: false), cts.Token);
                var body = await WithWatchdogResult(handler.BodyTask, cts.Token, "OnResponseStartAsync");

                switch (position)
                {
                    case UploaderPosition.WindowWait:
                        await TestWait.UntilAsync(() => HasSendWindowWaiter(conn), "the uploader did not wait for window");
                        break;
                    case UploaderPosition.DataWrite:
                        held = gate.BlockWrite(count => count > LargestControlFrameBytes);
                        await serverCodec.WriteFrameAsync(BuildWindowUpdateFrame(headers.StreamId, 1024), cts.Token);
                        break;
                    case UploaderPosition.BodyRead:
                        held = requestBody.ReadStarted;
                        break;
                }

                if (held != null)
                    await WithWatchdog(held, cts.Token, $"the uploader to reach {position}");

                requestCts.Cancel();
                gate.Release();
                requestBody.Release();

                await AssertCancelledAsync(dispatch, cts.Token, "the cancelled dispatch to end");
                await AssertResetAsync(serverCodec, headers.StreamId, Http2ErrorCode.Cancel, cts.Token);

                // The body source and the pending handler hold the last references, released in either order.
                if (handlerFailsBeforeBodyDispose)
                    handler.Fail(new InvalidOperationException("late handler failure"));
                await body.DisposeAsync();
                if (!handlerFailsBeforeBodyDispose)
                    handler.Fail(new InvalidOperationException("late handler failure"));

                await PoolLeakAssertReleasedAsync(conn, new[] { stream }, "after the cancelled upload");
                await AssertStreamsRemovedAsync(conn, "the cancelled stream was reset");

                var next = PoolLeakGetAsync(conn, "/next", cts.Token);
                var nextHeaders = await PoolLeakReadHeadersAsync(serverCodec, cts.Token);
                await serverCodec.WriteFrameAsync(
                    BuildResponseHeadersFrame(nextHeaders.StreamId, 200, endStream: true), cts.Token);
                using (var response = await WithWatchdogResult(next, cts.Token, "the next request's response"))
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

                Assert.IsTrue(conn.IsAlive);
                conn.Dispose();
            });
        }

        private static bool HasSendWindowWaiter(Http2Connection conn)
        {
            var field = typeof(Http2Connection).GetField(
                "_sendWindowSignal", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field);
            return field.GetValue(conn) != null;
        }

        /// <summary>A request body whose first read ignores its token and returns data after <see cref="Release"/>.</summary>
        private sealed class TokenIgnoringReadStream : MemoryStream
        {
            private readonly TaskCompletionSource<bool> _readStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> _release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TokenIgnoringReadStream()
                : base(new byte[4096])
            {
            }

            public Task ReadStarted => _readStarted.Task;

            public void Release() => _release.TrySetResult(true);

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _readStarted.TrySetResult(true);
                await _release.Task.ConfigureAwait(false);
                return Read(buffer.Span);
            }

            public override async Task<int> ReadAsync(
                byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                await ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).ConfigureAwait(false);
        }
    }
}
