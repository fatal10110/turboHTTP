using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1696: the server answers before the upload ends (RFC 9113 Section 8.1), then the upload fails. The
    /// failure belongs to the response body: OnResponseStart was the handler's callback, so OnResponseError
    /// never follows it, whatever ended the upload.
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [TestCase(HttpMethod.PUT)]
        [TestCase(HttpMethod.POST)]
        public void UploadAfterResponseStart_ConnectionLost_FaultsOnlyTheBody(HttpMethod method)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness();
                Stream server = null;
                Task dataBlocked = null;
                harness.AddIdleConnection(
                    (codec, stream, ct) =>
                    {
                        server = stream;
                        return ServeEarlyResponseAsync(codec, new ExpectLog(), () => dataBlocked, ct);
                    },
                    null,
                    cts.Token,
                    wrapClientStream: inner =>
                    {
                        var gated = new GatedWriteStream(inner);
                        dataBlocked = gated.BlockWrite(count => count > 1024);
                        return gated;
                    });
                var spareUsed = AddSpareConnection(harness, cts.Token);

                var upload = NewBlockedUpload(method);
                var handler = new RecordingHandler();
                var dispatch = DispatchCapturingAsync(harness, upload, handler, new RequestContext(upload), cts.Token);
                await WaitForConditionAsync(() => handler.ResponseStarted.Task.IsCompleted, cts.Token);
                Assert.IsFalse(dispatch.IsCompleted, "the DATA write is still blocked");

                server.Dispose();
                var thrown = await dispatch;

                AssertOnlyResponseStart(handler, thrown);
                var error = await ReadBodyFailureAsync(handler);
                Assert.IsInstanceOf<UHttpException>(error, error?.ToString());
                Assert.AreEqual(UHttpErrorType.NetworkError, ((UHttpException)error).HttpError.Type, error.ToString());
                Assert.IsFalse(Volatile.Read(ref spareUsed.Value), "a request whose response started is not replayed");
                await handler.Body.DisposeAsync();
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);
                Assert.AreEqual(0, Volatile.Read(ref handler.ErrorCount), "no late OnResponseError either");
            });
        }

        /// <summary>
        /// A body source that throws: an I/O fault, or a cancellation nobody asked for (its own token).
        /// </summary>
        [TestCase(false, UHttpErrorType.InvalidRequest)]
        [TestCase(true, UHttpErrorType.NetworkError)]
        public void UploadAfterResponseStart_BodySourceThrows_FaultsOnlyTheBody(bool throwsCancellation, UHttpErrorType expected)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness();
                var source = new ReleasedFaultStream(
                    throwsCancellation ? (Exception)new OperationCanceledException(BodySourceFault) : new IOException(BodySourceFault));
                var log = new ExpectLog();
                harness.AddIdleConnection(
                    (codec, ct) => ServeEarlyResponseAsync(codec, log, () => source.ReadStarted, ct), cts.Token);
                var spareUsed = AddSpareConnection(harness, cts.Token);

                var upload = NewUpload().WithStreamBody(source, 4096);
                var handler = new RecordingHandler();
                var dispatch = DispatchCapturingAsync(harness, upload, handler, new RequestContext(upload), cts.Token);
                await WaitForConditionAsync(() => handler.ResponseStarted.Task.IsCompleted, cts.Token);
                Assert.IsFalse(dispatch.IsCompleted, "the body source is still being read");

                source.Release();
                var thrown = await dispatch;

                AssertOnlyResponseStart(handler, thrown);
                var error = await ReadBodyFailureAsync(handler);
                Assert.IsInstanceOf<UHttpException>(error, error?.ToString());
                Assert.AreEqual(expected, ((UHttpException)error).HttpError.Type, error.ToString());
                StringAssert.Contains(BodySourceFault, error.ToString());
                await handler.Body.DisposeAsync();
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                // The failure is the stream's own: the connection stays, and the stream was reset once.
                await AssertConnectionStaysAsync(harness, spareUsed, cts.Token);
                Assert.AreEqual(
                    1,
                    log.Snapshot().Count(e => e.StartsWith("RST", StringComparison.Ordinal)),
                    "the unfinished upload ends with one RST_STREAM");
            });
        }

        /// <summary>
        /// The response was received completely before the upload failed: it stays delivered and readable.
        /// </summary>
        [Test]
        public void UploadAfterCompleteResponse_BodySourceThrows_KeepsTheResponse()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                long streamsBefore = ActiveStreamCount();
                using var harness = new Harness();
                var source = new ReleasedFaultStream(new IOException(BodySourceFault));
                var log = new ExpectLog();
                var responseReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                harness.AddIdleConnection(
                    (codec, ct) => ServeExpectAsync(
                        codec,
                        log,
                        async (request, _) =>
                        {
                            if (request.Path != "/upload")
                                return;

                            await source.ReadStarted;
                            await WriteCompleteResponseAsync(codec, request.StreamId, "done", ct);
                            responseReceived.TrySetResult(true);
                        },
                        request => RespondAsync(codec, request, ct),
                        ct),
                    cts.Token);
                var spareUsed = AddSpareConnection(harness, cts.Token);

                var upload = NewUpload().WithStreamBody(source, 4096);
                var handler = new RecordingHandler();
                var dispatch = DispatchCapturingAsync(harness, upload, handler, new RequestContext(upload), cts.Token);
                await WaitForConditionAsync(
                    () => responseReceived.Task.IsCompleted && handler.ResponseStarted.Task.IsCompleted, cts.Token);
                Assert.IsFalse(dispatch.IsCompleted, "the body source is still being read");

                source.Release();
                var thrown = await dispatch;

                AssertOnlyResponseStart(handler, thrown);
                var body = new MemoryStream();
                var buffer = new byte[16];
                int read;
                while ((read = await handler.Body.ReadAsync(buffer, cts.Token)) > 0)
                    body.Write(buffer, 0, read);
                Assert.AreEqual("done", Encoding.ASCII.GetString(body.ToArray()));
                await handler.Body.DisposeAsync();
                await WaitForQueuedCallbacksAsync(streamsBefore, cts.Token);

                await AssertConnectionStaysAsync(harness, spareUsed, cts.Token);
                Assert.AreEqual(
                    1,
                    log.Snapshot().Count(e => e.StartsWith("RST", StringComparison.Ordinal)),
                    "the unfinished upload ends with one RST_STREAM");
            });
        }

        /// <summary>
        /// The body source answers the request token with an exception of its own: the caller's cancellation
        /// still leaves as a cancellation, and the deadline still fails the body with Timeout (#711).
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void UploadAfterResponseStart_BodySourceThrowsOnRequestToken_KeepsTheTokensCause(bool callerCancels)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var caller = new CancellationTokenSource();
                using var harness = new Harness();
                var source = new ReleasedFaultStream(new InvalidOperationException(BodySourceFault));
                harness.AddIdleConnection(
                    (codec, ct) => ServeEarlyResponseAsync(codec, new ExpectLog(), () => source.ReadStarted, ct), cts.Token);

                // The deadline leaves room for the response to start first on a slow runner.
                var upload = NewUpload()
                    .WithStreamBody(source, 4096)
                    .WithTimeout(callerCancels ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(3));
                var handler = new RecordingHandler();
                var dispatch = DispatchCapturingAsync(harness, upload, handler, new RequestContext(upload), caller.Token);
                await WaitForConditionAsync(() => handler.ResponseStarted.Task.IsCompleted, cts.Token);

                if (callerCancels)
                    caller.Cancel();
                var thrown = await dispatch;

                var error = await ReadBodyFailureAsync(handler);
                if (callerCancels)
                {
                    Assert.IsInstanceOf<OperationCanceledException>(thrown, thrown?.ToString());
                    Assert.AreEqual(1, Volatile.Read(ref handler.ResponseStartCount));
                    Assert.AreEqual(0, Volatile.Read(ref handler.ErrorCount), "a cancellation is no error callback");
                    Assert.IsInstanceOf<OperationCanceledException>(error, error?.ToString());
                }
                else
                {
                    AssertOnlyResponseStart(handler, thrown);
                    Assert.IsInstanceOf<UHttpException>(error, error?.ToString());
                    Assert.AreEqual(UHttpErrorType.Timeout, ((UHttpException)error).HttpError.Type, error.ToString());
                }

                await handler.Body.DisposeAsync();
            });
        }

        /// <summary>
        /// The handler reads the body in OnResponseStartAsync and lets its failure escape: that is a handler
        /// fault, reported once with the handler's own exception.
        /// </summary>
        [Test]
        public void UploadAfterResponseStart_HandlerRethrowsTheBodyFailure_IsReportedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                var source = new ReleasedFaultStream(new IOException(BodySourceFault));
                harness.AddIdleConnection(
                    (codec, ct) => ServeEarlyResponseAsync(codec, new ExpectLog(), () => source.ReadStarted, ct), cts.Token);

                var upload = NewUpload().WithStreamBody(source, 4096);
                var handler = new BodyRethrowingHandler(cts.Token);
                var dispatch = DispatchCapturingAsync(harness, upload, handler, new RequestContext(upload), cts.Token);
                await WaitForConditionAsync(() => handler.ReadStarted, cts.Token);
                Assert.IsFalse(dispatch.IsCompleted);

                source.Release();
                var thrown = await dispatch;

                Assert.IsNull(thrown, thrown?.ToString());
                Assert.IsNotNull(handler.BodyFailure);
                Assert.AreEqual(1, handler.ErrorCallbacks, "the handler's fault is reported once");
                Assert.AreSame(handler.BodyFailure, handler.Error, "with the exception the handler threw");
            });
        }

        // --- Helpers ---

        private const string BodySourceFault = "request body source failed";

        /// <summary>
        /// Answers "/upload" with 200 and no END_STREAM once <paramref name="uploadBlocked"/> completes.
        /// </summary>
        private static Task ServeEarlyResponseAsync(
            Http2FrameCodec codec, ExpectLog log, Func<Task> uploadBlocked, CancellationToken ct) =>
            ServeExpectAsync(
                codec,
                log,
                async (request, _) =>
                {
                    if (request.Path != "/upload")
                        return;

                    await uploadBlocked();
                    await WriteResponseHeadersAsync(codec, request.StreamId, ct);
                },
                request => RespondAsync(codec, request, ct),
                ct);

        /// <summary>
        /// Writes 200 with <paramref name="text"/> and END_STREAM, and returns once the client has processed
        /// it: the client answers the PING behind the DATA frame in order (RFC 9113 Section 6.7).
        /// </summary>
        private static async Task WriteCompleteResponseAsync(
            Http2FrameCodec codec, int streamId, string text, CancellationToken ct)
        {
            await WriteResponseHeadersAsync(codec, streamId, ct);
            var payload = Encoding.ASCII.GetBytes(text);
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Data,
                Flags = Http2FrameFlags.EndStream,
                StreamId = streamId,
                Payload = payload,
                Length = payload.Length
            }, ct);
            await codec.WriteFrameAsync(new Http2Frame
            {
                Type = Http2FrameType.Ping,
                Flags = Http2FrameFlags.None,
                StreamId = 0,
                Payload = new byte[8],
                Length = 8
            }, ct);

            Http2Frame frame;
            do
            {
                frame = await codec.ReadFrameAsync(16384, ct);
            }
            while (frame.Type != Http2FrameType.Ping || !frame.HasFlag(Http2FrameFlags.Ack));
        }

        private static void AssertOnlyResponseStart(RecordingHandler handler, Exception thrown)
        {
            Assert.IsNull(thrown, thrown?.ToString());
            Assert.AreEqual(1, Volatile.Read(ref handler.ResponseStartCount), "OnResponseStart runs once");
            Assert.AreEqual(0, Volatile.Read(ref handler.ErrorCount), "OnResponseError never follows OnResponseStart");
        }

        private static Task<Exception> ReadBodyFailureAsync(RecordingHandler handler)
        {
            Assert.IsNotNull(handler.Body);
            return CaptureAsync(async () => await handler.Body.ReadAsync(new byte[16], CancellationToken.None));
        }

        /// <summary>A body source whose read ends with the given fault, on release or when its token fires.</summary>
        private sealed class ReleasedFaultStream : MemoryStream
        {
            private readonly Exception _fault;
            private readonly TaskCompletionSource<bool> _readStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _release =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public ReleasedFaultStream(Exception fault)
            {
                _fault = fault;
            }

            public Task ReadStarted => _readStarted.Task;

            public void Release() => _release.TrySetResult(true);

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                _readStarted.TrySetResult(true);
                using (cancellationToken.Register(Release))
                    await _release.Task;
                throw _fault;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(ReadAsync(Array.Empty<byte>(), 0, 0, cancellationToken));
        }

        /// <summary>Reads the body inside OnResponseStartAsync and rethrows its failure.</summary>
        private sealed class BodyRethrowingHandler : IHttpHandler
        {
            private readonly CancellationToken _testToken;
            private int _readStarted;
            private int _errorCallbacks;

            public BodyRethrowingHandler(CancellationToken testToken)
            {
                _testToken = testToken;
            }

            public bool ReadStarted => Volatile.Read(ref _readStarted) != 0;
            public int ErrorCallbacks => Volatile.Read(ref _errorCallbacks);
            public Exception BodyFailure { get; private set; }
            public UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(
                int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                try
                {
                    var read = body.ReadAsync(new byte[16], _testToken);
                    Volatile.Write(ref _readStarted, 1);
                    await read;
                }
                catch (Exception ex)
                {
                    BodyFailure = ex;
                    throw;
                }
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
                Interlocked.Increment(ref _errorCallbacks);
            }
        }
    }
}
