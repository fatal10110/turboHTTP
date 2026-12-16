using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// HTTP/2 failure kinds that must match HTTP/1.1: a transport disposed while a buffered response body is
    /// in flight is a <see cref="UHttpErrorType.NetworkError"/>, not a timeout (#1338); a request body source
    /// that fails or ends short is the caller's <see cref="UHttpErrorType.InvalidRequest"/>, never replayed
    /// (#1345, as #1347 made it on HTTP/1.1).
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        private static readonly byte[] FirstBodyChunk = { 0x68, 0x65, 0x6c, 0x6c, 0x6f };

        [Test]
        public void TransportDispose_AfterFirstBodyBytes_BufferedDispatch_IsNetworkError()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();

                // HEADERS and a first DATA frame, then the body stalls: only the dispose can end it.
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(codec, async (c, request) =>
                    {
                        await WriteResponseHeadersAsync(c, request.StreamId, ct);
                        await c.WriteFrameAsync(new Http2Frame
                        {
                            Type = Http2FrameType.Data,
                            StreamId = request.StreamId,
                            Payload = FirstBodyChunk,
                            Length = FirstBodyChunk.Length
                        }, ct);
                    }, ct),
                    cts.Token);

                // A buffered exchange: the handler reads the body inside OnResponseStartAsync, as the buffered
                // collector does, so the dispatch (and its request-token registration on the stream) is still
                // running while the body is read.
                var request = new UHttpRequest(
                    HttpMethod.POST,
                    new Uri($"https://{Host}:{Port}/download"),
                    body: new byte[16]);
                var handler = new BodyReadingHandler(FirstBodyChunk.Length, cts.Token);
                var dispatch = CaptureAsync(() => harness.Transport.DispatchAsync(
                    request,
                    handler,
                    new RequestContext(request),
                    cts.Token));

                await handler.FirstBytesConsumed.Task;
                harness.Transport.Dispose();

                var failure = await handler.BodyFailure.Task;
                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                var error = ((UHttpException)failure).HttpError;
                Assert.AreEqual(UHttpErrorType.NetworkError, error.Type, failure.ToString());
                StringAssert.Contains("disposed", error.Message);

                // The handler rethrew the body failure; the dispatch only has to finish (a UHttpException a
                // handler throws goes back to it through OnResponseError, which records nothing new here).
                await dispatch;
                Assert.IsFalse(cts.IsCancellationRequested);
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BodyStreamThrows_IsInvalidRequest_WithTheCause_AndOpenedOnce(bool knownLength)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection((codec, ct) => ServeAsync(codec, (c, request) => Task.CompletedTask, ct), cts.Token);

                using var client = NewClient(harness);
                int opens = 0;
                var request = client.Put($"https://{Host}:{Port}/upload").WithBodyFactory(
                    _ =>
                    {
                        Interlocked.Increment(ref opens);
                        return new ValueTask<Stream>(new FaultingReadStream(_ => new IOException("disk read failed")));
                    },
                    knownLength ? 100 : (long?)null);

                var failure = await CaptureAsync(() => client.SendBufferedAsync(request, cts.Token));

                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                var error = ((UHttpException)failure).HttpError;
                Assert.AreEqual(UHttpErrorType.InvalidRequest, error.Type, failure.ToString());
                Assert.IsFalse(error.IsRetryable());
                Assert.IsInstanceOf<IOException>(error.InnerException?.InnerException, failure.ToString());
                StringAssert.Contains("disk read failed", error.Message);
                Assert.AreEqual(1, Volatile.Read(ref opens), "The body source must not be opened a second time.");
            });
        }

        [Test]
        public void BodyFactoryThrows_IsInvalidRequest_WithTheCause_AndOpenedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection((codec, ct) => ServeAsync(codec, (c, request) => Task.CompletedTask, ct), cts.Token);

                using var client = NewClient(harness);
                int opens = 0;
                var request = client.Put($"https://{Host}:{Port}/upload").WithBodyFactory(
                    _ =>
                    {
                        Interlocked.Increment(ref opens);
                        throw new FileNotFoundException("missing upload file");
                    },
                    100);

                var failure = await CaptureAsync(() => client.SendBufferedAsync(request, cts.Token));

                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                var error = ((UHttpException)failure).HttpError;
                Assert.AreEqual(UHttpErrorType.InvalidRequest, error.Type, failure.ToString());
                Assert.IsInstanceOf<FileNotFoundException>(error.InnerException?.InnerException, failure.ToString());
                Assert.AreEqual(1, Volatile.Read(ref opens));
            });
        }

        [Test]
        public void ShortKnownLengthBody_IsInvalidRequest_AndOpenedOnce()
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection((codec, ct) => ServeAsync(codec, (c, request) => Task.CompletedTask, ct), cts.Token);

                using var client = NewClient(harness);
                int opens = 0;
                var request = client.Put($"https://{Host}:{Port}/upload").WithBodyFactory(
                    _ =>
                    {
                        Interlocked.Increment(ref opens);
                        return new ValueTask<Stream>(new MemoryStream(new byte[50], writable: false));
                    },
                    100);

                var failure = await CaptureAsync(() => client.SendBufferedAsync(request, cts.Token));

                // RFC 9110 Section 8.6 / RFC 9113 Section 8.1.1: the declared length cannot be honored.
                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                var error = ((UHttpException)failure).HttpError;
                Assert.AreEqual(UHttpErrorType.InvalidRequest, error.Type, failure.ToString());
                StringAssert.Contains("declared Content-Length", error.Message);
                Assert.AreEqual(1, Volatile.Read(ref opens));
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BodyStreamCancelledByCaller_IsTheCallersCancellation(bool reportsAsIOException)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var caller = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                using var harness = new Harness();
                harness.AddIdleConnection((codec, ct) => ServeAsync(codec, (c, request) => Task.CompletedTask, ct), cts.Token);

                using var client = NewClient(harness);
                var stream = new BlockingReadStream(reportsAsIOException);
                var request = client.Put($"https://{Host}:{Port}/upload")
                    .WithBodyFactory(_ => new ValueTask<Stream>(stream), 100);

                var send = CaptureAsync(() => client.SendBufferedAsync(request, caller.Token));
                await stream.ReadStarted.Task;
                caller.Cancel();

                var failure = await send;
                Assert.IsInstanceOf<OperationCanceledException>(failure, failure?.ToString());
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BodyStreamCancelledByDeadline_IsTimeout(bool reportsAsIOException)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection((codec, ct) => ServeAsync(codec, (c, request) => Task.CompletedTask, ct), cts.Token);

                using var client = NewClient(harness);
                var stream = new BlockingReadStream(reportsAsIOException);
                var request = client.Put($"https://{Host}:{Port}/upload")
                    .WithBodyFactory(_ => new ValueTask<Stream>(stream), 100)
                    .WithTimeout(TimeSpan.FromMilliseconds(500));

                var failure = await CaptureAsync(() => client.SendBufferedAsync(request, cts.Token));

                Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
                Assert.AreEqual(UHttpErrorType.Timeout, ((UHttpException)failure).HttpError.Type, failure.ToString());
                Assert.IsFalse(cts.IsCancellationRequested);
            });
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ClassifyDispatchFailure_BodySourceFault_IsInvalidRequest_NeverReplayable(bool responseStarted, bool connectionClosed)
        {
            var fault = Http11RequestException.FromBodySource(new IOException("disk read failed"));

            var classified = Http2Connection.ClassifyDispatchFailure(fault, responseStarted, connectionClosed);

            Assert.IsNotInstanceOf<Http2RetryableRequestException>(classified, "a body source fault is never replayed");
            Assert.IsNull(RawSocketTransport.FindH2Retryable(classified));
            Assert.IsInstanceOf<UHttpException>(classified);
            Assert.AreEqual(UHttpErrorType.InvalidRequest, ((UHttpException)classified).HttpError.Type);
            Assert.AreSame(fault, ((UHttpException)classified).HttpError.InnerException);
        }

        /// <summary>
        /// Reads the body inside <see cref="IHttpHandler.OnResponseStartAsync"/>: signals once the first
        /// <c>firstBytes</c> bytes are consumed, then keeps reading and rethrows the failure that ends the
        /// body (also published in <see cref="BodyFailure"/>).
        /// </summary>
        private sealed class BodyReadingHandler : IHttpHandler
        {
            private readonly int _firstBytes;
            private readonly CancellationToken _testToken;

            public BodyReadingHandler(int firstBytes, CancellationToken testToken)
            {
                _firstBytes = firstBytes;
                _testToken = testToken;
            }

            public readonly TaskCompletionSource<bool> FirstBytesConsumed =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public readonly TaskCompletionSource<Exception> BodyFailure =
                new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public async ValueTask OnResponseStartAsync(int statusCode, HttpHeaders headers, IResponseBodySource body, RequestContext context)
            {
                var buffer = new byte[64];
                try
                {
                    int consumed = 0;
                    while (consumed < _firstBytes)
                    {
                        int read = await body.ReadAsync(new Memory<byte>(buffer, consumed, buffer.Length - consumed), _testToken);
                        if (read <= 0)
                            throw new InvalidOperationException("The body ended before its first DATA bytes.");
                        consumed += read;
                    }

                    FirstBytesConsumed.TrySetResult(true);
                    while (await body.ReadAsync(buffer, _testToken) > 0)
                    {
                    }

                    BodyFailure.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    FirstBytesConsumed.TrySetException(ex);
                    BodyFailure.TrySetResult(ex);
                    throw;
                }
                finally
                {
                    await body.DisposeAsync();
                }
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                FirstBytesConsumed.TrySetException(error);
                BodyFailure.TrySetResult(error);
            }
        }

        /// <summary>A body stream whose every read fails with the given exception.</summary>
        private sealed class FaultingReadStream : Stream
        {
            private readonly Func<CancellationToken, Exception> _fault;

            public FaultingReadStream(Func<CancellationToken, Exception> fault)
            {
                _fault = fault;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw _fault(CancellationToken.None);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromException<int>(_fault(cancellationToken));
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                new ValueTask<int>(Task.FromException<int>(_fault(cancellationToken)));
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>
        /// A body stream whose first read waits for the request token, then reports its cancellation
        /// as an <see cref="IOException"/> (as socket-backed streams do) or as an
        /// <see cref="OperationCanceledException"/>.
        /// </summary>
        private sealed class BlockingReadStream : Stream
        {
            private readonly bool _reportsAsIOException;

            public BlockingReadStream(bool reportsAsIOException)
            {
                _reportsAsIOException = reportsAsIOException;
            }

            public readonly TaskCompletionSource<bool> ReadStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                ReadStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_reportsAsIOException)
                {
                    throw new IOException("read aborted");
                }

                return 0;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
