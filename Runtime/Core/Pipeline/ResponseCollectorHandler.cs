using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Core
{
    /// <summary>
    /// An internal handler that buffers an <see cref="IResponseBodySource"/> into a <see cref="UHttpResponse"/>.
    /// </summary>
    /// <remarks>
    /// It is its own completion source instead of holding one: one object less per request (#120). Only the members
    /// declared here complete it, each after claiming the outcome. It is never pooled: an interceptor or a late
    /// transport callback can still hold it after the response was returned.
    /// </remarks>
    internal sealed class BufferedResponseCollectorHandler : TaskCompletionSource<UHttpResponse>, IDispatchCollector
    {
        // The value of _outcome once one outcome has won.
        private static readonly object Claimed = new object();

        private readonly CancellationToken _cancellationToken;
        private readonly long _maxBodyBytes;

        // Largest declared body that sizes its first segment (below the 85 KB large-object threshold);
        // larger or unknown bodies use SegmentedBuffer.DefaultSegmentSize segments.
        internal const int MaxPresizedBodyBytes = 64 * 1024;

        // Buffer for the end-of-body read once a declared body has filled its segment exactly.
        private const int EndProbeBytes = 256;

        private UHttpRequest _request;
        // null, then the staged UHttpResponse, then Claimed (also straight from null). It moves only through
        // Interlocked, so exactly one caller claims the outcome, and that caller takes the staged response with it.
        private object _outcome;

        internal BufferedResponseCollectorHandler(
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken,
            long maxBodyBytes = UHttpClientOptions.DefaultMaxBufferedResponseBodySize)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _request = request;
            _ = context ?? throw new ArgumentNullException(nameof(context));
            _cancellationToken = cancellationToken;
            _maxBodyBytes = maxBodyBytes;
        }

        /// <summary>
        /// Gets the task that completes with the fully collected HTTP response.
        /// </summary>
        public Task<UHttpResponse> ResponseTask => Task;

        public UHttpRequestBody HeldRequestBody { get; set; }

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
            if (request != null)
                _request = request;
        }

        public ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            if (body == null)
                throw new ArgumentNullException(nameof(body));

            return CollectAsync(statusCode, headers, body, context);
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            if (!TryClaimCompletion(out var stagedResponse))
                return;

            // Resolve before disposing the staged response: its Dispose runs the body owner, which can
            // be user code, and releases the request, and a throw there must not leave the task pending (#537).
            TrySetException(DispatchCompletion.ClassifyReportedError(error, _cancellationToken));
            stagedResponse?.Dispose();
        }

        /// <summary>
        /// Fails the response task with the specified exception.
        /// </summary>
        public void Fail(Exception ex)
        {
            if (!TryClaimCompletion(out var stagedResponse))
                return;

            // Resolve before disposing the staged response, so a throwing Dispose cannot leave the task
            // pending (#537).
            TrySetException(DispatchCompletion.ClassifyFailure(ex, _cancellationToken));
            stagedResponse?.Dispose();
        }

        /// <summary>
        /// Cancels the response task.
        /// </summary>
        public void Cancel()
        {
            if (!TryClaimCompletion(out var stagedResponse))
                return;

            // Resolve before disposing the staged response, so a throwing Dispose cannot leave the task
            // pending (#537).
            TrySetCanceled();
            stagedResponse?.Dispose();
        }

        public void EnsureCompleted()
        {
            if (!TryClaimCompletion(out var stagedResponse))
                return;

            if (stagedResponse != null)
            {
                TrySetResult(stagedResponse);
                return;
            }

            TrySetException(new InvalidOperationException(
                "Pipeline completed without delivering a response."));
        }

        private async ValueTask CollectAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            SegmentedBuffer bufferedBody = null;
            DetachedBufferedBody detachedBody = default;
            byte[] rented = null;
            bool detached = false;
            IDisposable detachedOwner = null;
            bool detachedOwnershipTransferred = false;
            HttpHeaders trailers = HttpHeaders.Empty;

            try
            {
                // The buffered cap applies here, where the bytes accumulate in memory; streamed bodies
                // are not capped (UHttpClientOptions.MaxBufferedResponseBodySize, 0 = unlimited).
                if (body.TryDetachBufferedBody(out detachedBody))
                {
                    detached = true;
                    RejectWholeBodyOverBufferedLimit(body, detachedBody.Sequence.Length);
                }
                else if (body.TryGetBufferedData(out var data))
                {
                    RejectWholeBodyOverBufferedLimit(body, data.Length);
                    if (!data.IsEmpty)
                    {
                        bufferedBody = new SegmentedBuffer();
                        bufferedBody.Write(data.Span);
                    }
                }
                else
                {
                    // Reads land in the segment memory itself (no intermediate copy, #1265). The declared
                    // length only sizes the first segment, bounded by MaxPresizedBodyBytes and the cap; the
                    // loop still reads until the source reports the end, so a short or long body behaves
                    // as it did with a fixed read buffer (framing is enforced by the source).
                    var declaredLength = body.Length;
                    var sizeHint = InitialSegmentSize(declaredLength);
                    bufferedBody = new SegmentedBuffer();
                    long totalRead = 0;
                    while (true)
                    {
                        int read;
                        if (declaredLength.HasValue
                            && totalRead == declaredLength.Value
                            && bufferedBody.WritableCapacity == 0)
                        {
                            // The declared body is in and its segment is full: look for the end through a
                            // small buffer instead of starting a segment that would stay empty.
                            rented ??= ByteArrayPool.Rent(EndProbeBytes);
                            read = await body.ReadAsync(rented, _cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                                break;

                            totalRead += read;
                            ThrowIfOverBufferedLimit(totalRead);
                            bufferedBody.Write(new ReadOnlySpan<byte>(rented, 0, read));
                            continue;
                        }

                        var destination = bufferedBody.GetWriteMemory(sizeHint);
                        sizeHint = 0;
                        read = await body.ReadAsync(destination, _cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                            break;

                        totalRead += read;
                        ThrowIfOverBufferedLimit(totalRead);
                        bufferedBody.Advance(read);
                    }

                    // The read that reported the end may have started a segment (an empty body, or an
                    // unknown length that ended on a segment boundary): return it now instead of holding
                    // it for the response's lifetime.
                    if (totalRead == 0)
                    {
                        bufferedBody.Dispose();
                        bufferedBody = null;
                    }
                    else
                    {
                        bufferedBody.TrimEmptyTail();
                    }
                }

                if (!detached)
                    trailers = await body.GetTrailersAsync(_cancellationToken).ConfigureAwait(false);

                UHttpResponse response = null;
                try
                {
                    if (detached)
                    {
                        detachedOwner = detachedBody.DetachOwner();
                        response = new UHttpResponse(
                            (HttpStatusCode)statusCode,
                            headers ?? new HttpHeaders(),
                            detachedBody.Sequence,
                            detachedOwner,
                            context.Elapsed,
                            _request,
                            // Sources refuse to detach when the message has trailers
                            // (IResponseBodySource.TryDetachBufferedBody), so there are none here.
                            trailers: HttpHeaders.Empty);
                        detachedOwnershipTransferred = true;
                        detachedOwner = null;
                    }
                    else
                    {
                        response = new UHttpResponse(
                            (HttpStatusCode)statusCode,
                            headers ?? new HttpHeaders(),
                            bufferedBody?.AsSequence() ?? ReadOnlySequence<byte>.Empty,
                            bufferedBody,
                            context.Elapsed,
                            _request,
                            trailers: trailers);
                    }

                    bufferedBody = null;

                    response.HoldRequest();
                    StageResponse(response);
                    response = null;
                }
                finally
                {
                    response?.Dispose();
                }
            }
            catch (Exception ex)
            {
                bufferedBody?.Dispose();
                detachedOwner?.Dispose();
                // Safe with detachedOwner.Dispose(): DetachOwner() transfers the shared owner token
                // out of detachedBody, so Dispose() becomes a no-op after transfer.
                if (detached && !detachedOwnershipTransferred)
                    detachedBody.Dispose();
                Fail(ex);
            }
            finally
            {
                if (rented != null)
                    ByteArrayPool.Return(rented);

                if (!detached)
                {
                    try
                    {
                        await body.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Fail(ex);
                    }
                }
            }
        }

        /// <summary>
        /// First segment size for a read-loop body: the declared length when it exceeds the default segment
        /// but stays within <see cref="MaxPresizedBodyBytes"/> and the buffered cap, so a known small body
        /// lands in one segment through one read; 0 (the default segment size) otherwise. The length is
        /// peer-declared, so it never sizes more than <see cref="MaxPresizedBodyBytes"/>.
        /// </summary>
        private int InitialSegmentSize(long? declaredLength)
        {
            if (!declaredLength.HasValue)
                return 0;

            var length = declaredLength.Value;
            if (length <= SegmentedBuffer.DefaultSegmentSize || length > MaxPresizedBodyBytes)
                return 0;
            if (_maxBodyBytes > 0 && length > _maxBodyBytes)
                return 0;

            return (int)length;
        }

        /// <summary>
        /// Applies the cap to a body the source handed over whole. The source saw a successful transfer, so the
        /// rejection is reported to it (and to the interceptors observing it) as an abort (#1946). The bytes stay
        /// the collector's to release.
        /// </summary>
        private void RejectWholeBodyOverBufferedLimit(IResponseBodySource body, long bufferedBytes)
        {
            if (IsOverBufferedLimit(bufferedBytes))
                ResponseBodyDiscardHelper.AbortQuietly(body);

            ThrowIfOverBufferedLimit(bufferedBytes);
        }

        private bool IsOverBufferedLimit(long bufferedBytes) =>
            _maxBodyBytes > 0 && bufferedBytes > _maxBodyBytes;

        private void ThrowIfOverBufferedLimit(long bufferedBytes)
        {
            if (IsOverBufferedLimit(bufferedBytes))
            {
                // A local policy limit, not a network failure: the same response exceeds it on every
                // attempt, so it must not be retryable (#540).
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.LimitExceeded,
                    $"Response body exceeds maximum size for a buffered response ({_maxBodyBytes} bytes, " +
                    "UHttpClientOptions.MaxBufferedResponseBodySize)"));
            }
        }

        private void StageResponse(UHttpResponse response)
        {
            if (response == null)
                throw new ArgumentNullException(nameof(response));

            // A second response, or one that comes after the outcome, is not delivered.
            if (Interlocked.CompareExchange(ref _outcome, response, null) != null)
                response.Dispose();
        }

        private bool TryClaimCompletion(out UHttpResponse stagedResponse)
        {
            var previous = Interlocked.Exchange(ref _outcome, Claimed);
            if (ReferenceEquals(previous, Claimed))
            {
                stagedResponse = null;
                return false;
            }

            stagedResponse = (UHttpResponse)previous;
            return true;
        }
    }
}
